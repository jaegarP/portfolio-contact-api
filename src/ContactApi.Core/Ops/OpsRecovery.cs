using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace ContactApi.Core.Ops;

/// <summary>Sends Xolve Ops password-reset codes.</summary>
public interface IOpsMailer
{
    Task SendResetCodeAsync(string email, string displayName, string code, CancellationToken ct);
}

/// <summary>For tests and local runs: remembers the codes instead of emailing them.</summary>
public sealed class LogOnlyOpsMailer : IOpsMailer
{
    public List<(string Email, string Code)> Sent { get; } = [];
    public Task SendResetCodeAsync(string email, string displayName, string code, CancellationToken ct)
    {
        Sent.Add((email, code));
        return Task.CompletedTask;
    }
}

/// <summary>
/// "Forgot your password?": a 6-digit code to the account's email (15 minutes, 5 tries, 3 codes per 15 minutes),
/// and each person keeping their own reset email in My account. Replies never say whether an account exists.
/// </summary>
public sealed partial class OpsService
{
    public IOpsMailer? Mailer { get; set; }

    private const string KReset = "opsreset";
    private static readonly TimeSpan ResetLife = TimeSpan.FromMinutes(15);
    private const int ResetTries = 5, ResetSends = 3;
    private const string ResetReply = "If that account has an email address, we've sent it a 6-digit code. It works for 15 minutes.";

    private sealed class ResetCode
    {
        public string Hash { get; set; } = "";
        public DateTimeOffset Expires { get; set; }
        public int Attempts { get; set; }
        public List<DateTimeOffset> Sent { get; set; } = [];
    }
    private sealed class ForgotIn { public string? Login { get; set; } }
    private sealed class ResetIn { public string? Login { get; set; } public string? Code { get; set; } public string? Password { get; set; } }
    private sealed class EmailIn { public string? Email { get; set; } public string? Password { get; set; } }

    [GeneratedRegex(@"^[^\s@]+@[^\s@]+\.[^\s@]+$")]
    private static partial Regex EmailRegex();

    private string ResetHash(string username, string code) =>
        Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(_options.TokenSecret), Encoding.UTF8.GetBytes($"ops-reset|{username}|{code}")));

    /// <summary>Username, or the email saved on the account.</summary>
    private async Task<OpsStaff?> FindStaffAsync(string? login, CancellationToken ct)
    {
        var l = (login ?? "").Trim().ToLowerInvariant();
        if (l.Length is 0 or > 200) return null;
        if (!l.Contains('@')) return UsernameRegex().IsMatch(l) ? await GetAsync<OpsStaff>(KStaff, l, ct) : null;
        var all = await _store.ListAsync(KStaff, null, ct);
        return all.Select(j => System.Text.Json.JsonSerializer.Deserialize<OpsStaff>(j, Json)!)
            .FirstOrDefault(s => string.Equals(s.Email, l, StringComparison.OrdinalIgnoreCase));
    }

    private async Task<OpsResult> ForgotAsync(ForgotIn i, CancellationToken ct)
    {
        if (Mailer is null) return OpsResult.Error(503, "Password reset by email isn't switched on yet. Please ask an administrator to reset it.");
        var staff = await FindStaffAsync(i.Login, ct);
        if (staff is null || !staff.Active || !EmailRegex().IsMatch(staff.Email ?? ""))
            return Ok(new { ok = true, message = ResetReply });

        var rec = await GetAsync<ResetCode>(KReset, staff.Username, ct) ?? new ResetCode();
        rec.Sent = rec.Sent.Where(t => Now - t < ResetLife).ToList();
        if (rec.Sent.Count >= ResetSends) return Ok(new { ok = true, message = ResetReply });

        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
        rec.Hash = ResetHash(staff.Username, code);
        rec.Expires = Now + ResetLife;
        rec.Attempts = 0;
        rec.Sent.Add(Now);
        await PutAsync(KReset, staff.Username, rec, ct);
        try { await Mailer.SendResetCodeAsync(staff.Email, staff.DisplayName, code, ct); }
        catch (Exception e) { _logger.LogError(e, "Could not email an Ops reset code."); return OpsResult.Error(502, "We couldn't send the email just now. Please try again in a minute."); }
        await LogAsync(staff.Username, "Asked for a password reset code", staff.Username, "Code emailed", ct);
        return Ok(new { ok = true, message = ResetReply });
    }

    private async Task<OpsResult> ResetAsync(ResetIn i, CancellationToken ct)
    {
        const string wrong = "That code isn't right or has expired. Ask for a new one.";
        var staff = await FindStaffAsync(i.Login, ct);
        var code = new string((i.Code ?? "").Where(char.IsAsciiDigit).ToArray());
        var rec = staff is null ? null : await GetAsync<ResetCode>(KReset, staff.Username, ct);
        if (staff is null || rec is null || rec.Expires < Now || rec.Attempts >= ResetTries || code.Length != 6)
            return OpsResult.Error(400, wrong);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(ResetHash(staff.Username, code)), Encoding.ASCII.GetBytes(rec.Hash)))
        {
            rec.Attempts++;
            await PutAsync(KReset, staff.Username, rec, ct);
            return OpsResult.Error(400, rec.Attempts >= ResetTries ? "Too many wrong codes. Ask for a new one." : wrong);
        }
        if (OpsPasswords.Problem(i.Password) is { } bad) return OpsResult.Error(400, bad);
        if (!staff.Active) return OpsResult.Error(403, "This account has been switched off. Please speak to an administrator.");

        staff.PasswordHash = OpsPasswords.Hash(i.Password!);
        staff.MustChangePassword = false;
        staff.SessionVersion++;
        staff.FailedLogins = 0;
        staff.LockedUntil = null;
        staff.LastLoginAt = Now;
        await PutAsync(KStaff, staff.Username, staff, ct);
        await _store.DeleteAsync(KReset, staff.Username, ct);
        await LogAsync(staff.Username, "Reset own password by email", staff.Username, "Other devices were signed out", ct);
        var me = new Me(staff, await PermissionsForAsync(staff, ct));
        return Ok(new { token = Token(staff), me = MeView(me) });
    }

    private async Task<OpsResult> SetOwnEmailAsync(Me me, EmailIn i, CancellationToken ct)
    {
        if (!OpsPasswords.Verify(i.Password ?? "", me.Staff.PasswordHash)) throw new OpsProblem(400, "Your password is not right.");
        var email = (i.Email ?? "").Trim();
        if (email.Length > 0 && (email.Length > 200 || !EmailRegex().IsMatch(email))) throw new OpsProblem(400, "Please check the email address.");
        if (email.Length > 0)
        {
            var other = await FindStaffAsync(email, ct);
            if (other is not null && other.Username != me.Staff.Username) throw new OpsProblem(409, "Another account already uses that email.");
        }
        me.Staff.Email = email;
        await PutAsync(KStaff, me.Staff.Username, me.Staff, ct);
        await LogAsync(me.Staff.Username, email.Length > 0 ? "Set own reset email" : "Removed own reset email", me.Staff.Username, "", ct);
        return Ok(new { ok = true, me = MeView(me) });
    }
}
