using System.Text.Json;
using ContactApi.Core.Ops;
using Microsoft.Extensions.Logging.Abstractions;

namespace ContactApi.Tests;

public class OpsShowcaseTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    private const string Logo = "data:image/png;base64,iVBORw0KGgo=";

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 12, 25, 9, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private readonly Clock _clock = new();
    private readonly OpsService _ops;

    public OpsShowcaseTests() => _ops = new OpsService(new InMemoryOpsStore(), new OpsOptions
    {
        TokenSecret = new string('s', 48), SetupCode = "setup-code-0123456789", AllowedOrigins = ["https://xolve-it.pages.dev"],
    }, NullLogger<OpsService>.Instance, _clock);

    private async Task<(int Status, JsonElement Body)> Call(string method, string path, object? body = null, string? token = null)
    {
        var bytes = body is null ? [] : JsonSerializer.SerializeToUtf8Bytes(body, Web);
        var r = await _ops.HandleAsync(new OpsRequest(method, path, token is null ? null : "Bearer " + token, "https://xolve-it.pages.dev",
            bytes.Length, new MemoryStream(bytes), new Dictionary<string, string>()), default);
        return (r.StatusCode, JsonSerializer.SerializeToElement(r.Body, Web));
    }

    private async Task<string> Owner() =>
        (await Call("POST", "setup", new { code = "setup-code-0123456789", username = "jp", displayName = "JP", password = "Owner-pass-2026!" })).Body.GetProperty("token").GetString()!;

    [Fact]
    public async Task Nothing_is_public_until_something_is_switched_on()
    {
        Assert.Empty(await _ops.PublicShowcaseAsync(default));
        var t = await Owner();
        var saved = await Call("POST", "showcase/save", new { kind = "Partner", name = "Ada Leather", link = "adaleather.com", logo = Logo, agreed = true }, t);
        Assert.Equal(200, saved.Status);
        Assert.Empty(await _ops.PublicShowcaseAsync(default));

        var id = saved.Body.GetProperty("items")[0].GetProperty("id").GetString();
        Assert.Equal(200, (await Call("POST", "showcase/save", new { id, visible = true }, t)).Status);
        var item = Assert.Single(await _ops.PublicShowcaseAsync(default));
        Assert.Equal(new PublicShowcaseItem("Partner", "Ada Leather", "", "https://adaleather.com/", Logo, false), item);

        Assert.Equal(200, (await Call("POST", "showcase/save", new { id, visible = false }, t)).Status);
        Assert.Empty(await _ops.PublicShowcaseAsync(default));
        Assert.Equal(200, (await Call("POST", "showcase/delete", new { id }, t)).Status);
        Assert.Equal(0, (await Call("GET", "showcase", token: t)).Body.GetProperty("items").GetArrayLength());
    }

    [Theory]
    [InlineData("Partner")]
    [InlineData("Client")]
    [InlineData("Certification")]
    public async Task Showing_needs_a_yes_first(string kind)
    {
        var t = await Owner();
        Assert.Equal(400, (await Call("POST", "showcase/save", new { kind, name = "Ada", visible = true }, t)).Status);
        Assert.Equal(200, (await Call("POST", "showcase/save", new { kind, name = "Ada", visible = true, agreed = true }, t)).Status);
        Assert.Single(await _ops.PublicShowcaseAsync(default));
    }

    [Fact]
    public async Task A_certification_leaves_the_site_after_its_last_day()
    {
        var t = await Owner();
        Assert.Equal(200, (await Call("POST", "showcase/save", new { kind = "Certification", name = "ISO", visible = true, agreed = true, until = "2026-12-26" }, t)).Status);
        _clock.Now = _clock.Now.AddDays(1);
        Assert.Single(await _ops.PublicShowcaseAsync(default));
        _clock.Now = _clock.Now.AddDays(1);
        Assert.Empty(await _ops.PublicShowcaseAsync(default));
    }

    [Theory]
    [InlineData("link", "javascript:alert(1)")]
    [InlineData("link", "javascript://x.com/%0aalert(1)")]
    [InlineData("link", "https://a:b@x.com")]
    [InlineData("link", "nonsense")]
    [InlineData("logo", "https://x.com/logo.png")]
    [InlineData("logo", "data:image/svg+xml;base64,PHN2Zz4=")]
    [InlineData("logo", "data:image/png;base64,AAAA\" onerror=\"x")]
    [InlineData("kind", "Friend")]
    [InlineData("name", " ")]
    public async Task Bad_details_are_refused(string field, string value)
    {
        var t = await Owner();
        var body = new Dictionary<string, object> { ["kind"] = "Partner", ["name"] = "Ada", [field] = value };
        Assert.Equal(400, (await Call("POST", "showcase/save", body, t)).Status);
    }

    [Fact]
    public async Task Only_people_with_permission_can_change_it()
    {
        Assert.Equal(401, (await Call("GET", "showcase")).Status);
        var owner = await Owner();
        await Call("POST", "staff/save", new { username = "ada", displayName = "Ada", level = 1, password = "Temp-pass-123" }, owner);
        var temp = (await Call("POST", "login", new { username = "ada", password = "Temp-pass-123" })).Body.GetProperty("token").GetString();
        var t = (await Call("POST", "me/password", new { current = "Temp-pass-123", @new = "Own-pass-4567" }, temp)).Body.GetProperty("token").GetString();
        Assert.Equal(403, (await Call("GET", "showcase", token: t)).Status);
        Assert.Equal(403, (await Call("POST", "showcase/save", new { kind = "Partner", name = "Ada" }, t)).Status);
        Assert.Equal(403, (await Call("POST", "showcase/delete", new { id = "S-1" }, t)).Status);
    }
}
