namespace ContactApi.Core.Ops;

// ---------------------------------------------------------------------------
// Xolve Ops: the team's operating platform. Same administrative idea as the
// Ledger Terminal (AshawoInc): staff log in, their level decides what they may
// do, every change goes into an audit log, and money owed is always worked out
// from the records (invoice minus payments) rather than typed in.
//
//   Ledger Terminal                 Xolve Ops
//   tbl_Employees / Designations -> Staff, levels 0 Owner, 1 Team member, 2 Administrator
//   tbl_EmployeeAccess           -> Permissions (actions per level, editable by the owner)
//   tbl_Log                      -> Audit log
//   tbl_Inventory (catalogue)    -> Services (the Xolutions)
//   tbl_CustomerPurchases        -> Jobs (agreed price, discount, payment plan, status)
//   payments overwrite received  -> Payments table (one row per payment, dated)
//   tbl_Customers + totals       -> Clients (totals calculated, never stored)
//   cash out                     -> Expenses
//   (new) website orders         -> Leads, created automatically by POST /api/order
// ---------------------------------------------------------------------------

public static class OpsLevels
{
    public const int Owner = 0;
    public const int Member = 1;
    public const int Admin = 2;

    public static readonly IReadOnlyDictionary<int, string> Names = new Dictionary<int, string>
    {
        [Owner] = "Owner",
        [Member] = "Team member",
        [Admin] = "Administrator",
    };

    public static bool IsValid(int level) => Names.ContainsKey(level);
}

/// <summary>Everything a level can be allowed to do (like tbl_EmployeeAccess in the Ledger Terminal).</summary>
public static class OpsActions
{
    public const string LeadsView = "leads.view";
    public const string LeadsEdit = "leads.edit";
    public const string JobsView = "jobs.view";
    public const string JobsEdit = "jobs.edit";
    public const string ClientsEdit = "clients.edit";
    public const string MoneyView = "money.view";
    public const string MoneyEdit = "money.edit";
    public const string RecordsDelete = "records.delete";
    public const string StaffManage = "staff.manage";
    public const string AuditView = "audit.view";
    public const string SettingsManage = "settings.manage";
    public const string ShowcaseEdit = "showcase.edit";

    public static readonly IReadOnlyList<(string Id, string Label)> All =
    [
        (LeadsView, "See website orders and leads"),
        (LeadsEdit, "Update leads, add notes, turn leads into jobs"),
        (JobsView, "See jobs and clients"),
        (JobsEdit, "Create and update jobs"),
        (ClientsEdit, "Add and edit clients"),
        (MoneyView, "See prices, payments, expenses and reports"),
        (MoneyEdit, "Set prices, record payments and expenses"),
        (RecordsDelete, "Delete records"),
        (StaffManage, "Add staff, change levels, reset passwords"),
        (AuditView, "See the audit log"),
        (SettingsManage, "Change what each level may do"),
        (ShowcaseEdit, "Choose the partners, clients and certifications on the website"),
    ];

    public static bool IsValid(string id) => All.Any(a => a.Id == id);

    /// <summary>Starting permissions. The owner always has everything.</summary>
    public static Dictionary<string, List<string>> Defaults() => new()
    {
        [OpsLevels.Member.ToString()] = [LeadsView, LeadsEdit, JobsView, JobsEdit, ClientsEdit],
        [OpsLevels.Admin.ToString()] = [LeadsView, LeadsEdit, JobsView, JobsEdit, ClientsEdit, MoneyView, MoneyEdit, RecordsDelete, StaffManage, AuditView, ShowcaseEdit],
    };
}

public static class OpsLists
{
    public static readonly string[] Services = ["Financial model", "Ledger Terminal", "Website", "Website Care", "Cloud", "E-Invoicing and Tax Set-up", "Budget Personal Plus", "Budget Business Plus", "Budget Business Pro", "Budget Business Pro Growth", "Budget Business Pro Premier", OrderValidator.Partnership, "Not sure yet", "Other"];
    public static readonly string[] ShowcaseKinds = ["Partner", "Client", "Certification"];
    public static readonly string[] LeadStatuses = ["New", "Contacted", "Quoted", "Won", "Lost"];
    public static readonly string[] JobStatuses = ["Not started", "In progress", "Delivered", "Closed", "Cancelled"];
    public static readonly string[] Currencies = ["NGN", "USD", "GBP", "EUR"];
    public static readonly string[] PaymentMethods = ["Bank transfer", "Cash", "POS / card", "Online payment", "Other"];
    public static readonly string[] ExpenseCategories =
        ["Software and hosting", "Data and airtime", "Marketing", "Staff and contractors", "Transport", "Equipment", "Office and power", "Tax, bank and fees", "Other"];
}

public sealed class OpsStaff
{
    public string Username { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public int Level { get; set; } = OpsLevels.Member;
    public string PasswordHash { get; set; } = "";
    public bool Active { get; set; } = true;
    public bool MustChangePassword { get; set; }
    /// <summary>Raised on password change, reset or deactivation: every older login token stops working.</summary>
    public int SessionVersion { get; set; } = 1;
    public int FailedLogins { get; set; }
    public DateTimeOffset? LockedUntil { get; set; }
    public string Email { get; set; } = "";
    public string Phone { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? LastLoginAt { get; set; }
}

public sealed class OpsPermissions
{
    /// <summary>Level ("1", "2") → allowed action ids. Level 0 (owner) is not stored: it may do everything.</summary>
    public Dictionary<string, List<string>> ByLevel { get; set; } = OpsActions.Defaults();
}

public sealed class OpsNote
{
    public DateTimeOffset At { get; set; }
    public string By { get; set; } = "";
    public string Text { get; set; } = "";
}

public sealed class OpsLead
{
    public string Id { get; set; } = "";
    /// <summary>"order" or "callback".</summary>
    public string Kind { get; set; } = "order";
    public string Service { get; set; } = "";
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public string Phone { get; set; } = "";
    public string ContactBy { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Details { get; set; } = "";
    public string Country { get; set; } = "";
    public string Currency { get; set; } = "";
    public string PriceShown { get; set; } = "";
    /// <summary>"Website" for orders from the site, "Manual" for walk-ins, calls and referrals typed in by staff.</summary>
    public string Source { get; set; } = "Website";
    public string Status { get; set; } = "New";
    public string AssignedTo { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string JobId { get; set; } = "";
    public List<OpsNote> Notes { get; set; } = [];
    public DateTimeOffset ReceivedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

public sealed class OpsClient
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Company { get; set; } = "";
    public string Email { get; set; } = "";
    public string Phone { get; set; } = "";
    public string Country { get; set; } = "";
    public string Notes { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
}

public sealed class OpsJob
{
    public string Id { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string LeadId { get; set; } = "";
    public string Service { get; set; } = "";
    public string Title { get; set; } = "";
    public string Currency { get; set; } = "NGN";
    /// <summary>The agreed price before any discount.</summary>
    public decimal Price { get; set; }
    public decimal Discount { get; set; }
    public string PaymentPlan { get; set; } = "";
    public string Status { get; set; } = "Not started";
    public string AssignedTo { get; set; } = "";
    public string StartDate { get; set; } = "";
    public string DueDate { get; set; } = "";
    public List<OpsNote> Notes { get; set; } = [];
    public DateTimeOffset CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }

    public decimal Invoiced => Math.Max(0, Price - Discount);
}

public sealed class OpsPayment
{
    public string Id { get; set; } = "";
    public string JobId { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string Currency { get; set; } = "NGN";
    public decimal Amount { get; set; }
    /// <summary>yyyy-MM-dd, the day the money arrived.</summary>
    public string Date { get; set; } = "";
    public string Method { get; set; } = "";
    public string Reference { get; set; } = "";
    public string RecordedBy { get; set; } = "";
    public DateTimeOffset RecordedAt { get; set; }
}

public sealed class OpsExpense
{
    public string Id { get; set; } = "";
    public string Date { get; set; } = "";
    public string Category { get; set; } = "";
    public string Description { get; set; } = "";
    public string Currency { get; set; } = "NGN";
    public decimal Amount { get; set; }
    public string PaidBy { get; set; } = "";
    public string JobId { get; set; } = "";
    public string RecordedBy { get; set; } = "";
    public DateTimeOffset RecordedAt { get; set; }
}

public sealed class OpsLogEntry
{
    public DateTimeOffset At { get; set; }
    public string By { get; set; } = "";
    public string Action { get; set; } = "";
    public string Target { get; set; } = "";
    public string Detail { get; set; } = "";
}
