using System.Globalization;
using System.Text.RegularExpressions;

namespace ContactApi.Core.Ops;

/// <summary>A partner brand, client or certification shown in the moving strip on the Xolve home page.</summary>
public sealed class OpsShowcaseItem
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Name { get; set; } = "";
    public string Note { get; set; } = "";
    public string Link { get; set; } = "";
    /// <summary>A small picture as a data address (the dashboard shrinks it first), or empty.</summary>
    public string Logo { get; set; } = "";
    /// <summary>The logo already spells the name, so the name isn't written beside it.</summary>
    public bool LogoOnly { get; set; }
    /// <summary>Partners and clients: they agreed to be shown. Certifications: we hold it.</summary>
    public bool Agreed { get; set; }
    public bool Visible { get; set; }
    /// <summary>Last day to show it (yyyy-MM-dd), e.g. when a certification runs out. Empty = no end.</summary>
    public string Until { get; set; } = "";
    public DateTimeOffset AddedAt { get; set; }
    public string AddedBy { get; set; } = "";
}

/// <summary>What the public home page receives: never who added an item, or anything hidden.</summary>
public sealed record PublicShowcaseItem(string Kind, string Name, string Note, string Link, string Logo, bool LogoOnly);

public sealed partial class OpsService
{
    private const string KShowcase = "showcase";
    public const int LogoMax = 120_000;

    /// <summary>Everything switched on and still current, for the home page. Empty until something is added.</summary>
    public async Task<IReadOnlyList<PublicShowcaseItem>> PublicShowcaseAsync(CancellationToken ct)
    {
        if (!_options.IsConfigured) return [];
        var today = Today();
        return (await AllAsync<OpsShowcaseItem>(KShowcase, ct))
            .Where(i => i.Visible && i.Agreed && (i.Until.Length == 0 || string.CompareOrdinal(i.Until, today) >= 0))
            .OrderBy(i => i.AddedAt)
            .Select(i => new PublicShowcaseItem(i.Kind, i.Name, i.Note, i.Link, i.Logo, i.LogoOnly))
            .ToList();
    }

    private string Today() => Now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private async Task<object> ShowcaseAsync(CancellationToken ct) =>
        new { ok = true, items = (await AllAsync<OpsShowcaseItem>(KShowcase, ct)).OrderBy(i => i.AddedAt).ToList() };

    private async Task<OpsResult> ListShowcaseAsync(Me me, CancellationToken ct)
    {
        Require(me, OpsActions.ShowcaseEdit);
        return Ok(await ShowcaseAsync(ct));
    }

    private async Task<OpsResult> SaveShowcaseAsync(Me me, ShowcaseIn i, CancellationToken ct)
    {
        Require(me, OpsActions.ShowcaseEdit);
        var isNew = string.IsNullOrWhiteSpace(i.Id);
        var s = isNew
            ? new OpsShowcaseItem { Id = await NewIdAsync(KShowcase, "S", ct), AddedAt = Now, AddedBy = me.Name }
            : await GetAsync<OpsShowcaseItem>(KShowcase, i.Id!, ct) ?? throw new OpsProblem(404, "That entry no longer exists.");
        var was = s.Visible;
        if (isNew || i.Kind is not null) s.Kind = OneOf(i.Kind ?? "", OpsLists.ShowcaseKinds, "type");
        if (i.Name is not null) s.Name = Line(i.Name, 60);
        if (i.Note is not null) s.Note = Line(i.Note, 60);
        if (i.Until is not null) s.Until = Date(i.Until, "last day", allowEmpty: true);
        if (i.Link is not null) s.Link = WebLink(i.Link);
        if (i.Logo is not null) s.Logo = LogoOrEmpty(i.Logo);
        s.LogoOnly = (i.LogoOnly ?? s.LogoOnly) && s.Logo.Length > 0;
        s.Agreed = i.Agreed ?? s.Agreed;
        s.Visible = i.Visible ?? s.Visible;
        if (s.Name.Length == 0) throw new OpsProblem(400, "Please enter the name.");
        if (s.Visible && !s.Agreed)
            throw new OpsProblem(400, s.Kind == "Certification"
                ? "Before it goes on the website, please confirm Xolve holds this certification."
                : "Before they go on the website, please confirm they've agreed to be shown.");
        await PutAsync(KShowcase, s.Id, s, ct);
        await LogAsync(me.Name, isNew ? "Added to website showcase" : was != s.Visible ? (s.Visible ? "Showed on website" : "Hid from website") : "Updated website showcase", s.Id, $"{s.Kind}: {s.Name}", ct);
        return Ok(await ShowcaseAsync(ct));
    }

    private async Task<OpsResult> DeleteShowcaseAsync(Me me, IdIn i, CancellationToken ct)
    {
        Require(me, OpsActions.ShowcaseEdit);
        var s = await GetAsync<OpsShowcaseItem>(KShowcase, i.Id ?? "", ct) ?? throw new OpsProblem(404, "That entry no longer exists.");
        await _store.DeleteAsync(KShowcase, s.Id, ct);
        await LogAsync(me.Name, "Removed from website showcase", s.Id, $"{s.Kind}: {s.Name}", ct);
        return Ok(await ShowcaseAsync(ct));
    }

    /// <summary>"brand.com" becomes "https://brand.com/"; anything that isn't an ordinary web address is refused.</summary>
    private static string WebLink(string raw)
    {
        var v = Line(raw, 300);
        if (v.Length == 0) return "";
        if (!v.Contains("://", StringComparison.Ordinal)) v = "https://" + v;
        return Uri.TryCreate(v, UriKind.Absolute, out var u) && u.Scheme is "https" or "http" && u.Host.Contains('.') && u.UserInfo.Length == 0
            ? u.AbsoluteUri
            : throw new OpsProblem(400, "That web address doesn't look right. It should be like brandname.com.");
    }

    private static string LogoOrEmpty(string logo)
    {
        if (logo.Length == 0) return "";
        if (logo.Length > LogoMax) throw new OpsProblem(400, "That picture is too big. Please use a smaller one.");
        return LogoRegex().IsMatch(logo) ? logo : throw new OpsProblem(400, "Please choose a picture file for the logo.");
    }

    [GeneratedRegex(@"\Adata:image/(?:png|webp|jpeg);base64,[A-Za-z0-9+/]+={0,2}\z")]
    private static partial Regex LogoRegex();

    private sealed class ShowcaseIn
    {
        public string? Id { get; set; } public string? Kind { get; set; } public string? Name { get; set; }
        public string? Note { get; set; } public string? Link { get; set; } public string? Logo { get; set; }
        public bool? LogoOnly { get; set; } public bool? Agreed { get; set; } public bool? Visible { get; set; }
        public string? Until { get; set; }
    }
}
