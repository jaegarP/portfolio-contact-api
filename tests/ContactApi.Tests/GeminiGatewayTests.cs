using System.Net;
using System.Text;
using System.Text.Json;
using ContactApi.Core.Ops;
using Microsoft.Extensions.Logging.Abstractions;

namespace ContactApi.Tests;

/// <summary>How we talk to Google's Gemini, and how its answers are read.</summary>
public class GeminiGatewayTests
{
    private sealed class Fake(HttpStatusCode status, string body) : HttpMessageHandler
    {
        public HttpRequestMessage? Request; public string? Sent; public int Calls; public int BusyFirst;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            if (++Calls <= BusyFirst) return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
            Request = r; Sent = await r.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
    private static readonly AiAsk Q = new("Be kind.", "<words>hi</words>", """{"type":"object","properties":{"a":{"type":"string"}},"required":["a"],"additionalProperties":false}""", 500);
    private static (GeminiGateway, Fake) Make(string body, HttpStatusCode status = HttpStatusCode.OK, bool paid = false)
    {
        var f = new Fake(status, body);
        return (new GeminiGateway(new HttpClient(f), "test-key", null, paid, NullLogger.Instance, retryMs: 0), f);
    }

    [Fact]
    public async Task Sends_the_key_in_a_header_and_reads_the_answer()
    {
        var (g, f) = Make("""{"candidates":[{"content":{"parts":[{"text":"thinking","thought":true},{"text":"{\"a\":"},{"text":"\"b\"}"}]},"finishReason":"STOP"}],"usageMetadata":{"promptTokenCount":1000,"candidatesTokenCount":100,"thoughtsTokenCount":100}}""");
        var r = await g.AskAsync(Q, CancellationToken.None);
        Assert.Equal(AiOutcome.Ok, r.Outcome);
        Assert.Equal("""{"a":"b"}""", r.Json);
        Assert.Equal(0.0008m, r.Usd);
        Assert.DoesNotContain("test-key", f.Request!.RequestUri!.ToString());
        Assert.Equal("test-key", f.Request.Headers.GetValues("x-goog-api-key").Single());
        using var d = JsonDocument.Parse(f.Sent!);
        Assert.Equal("object", d.RootElement.GetProperty("generationConfig").GetProperty("responseJsonSchema").GetProperty("type").GetString());
        Assert.True(g.Shared);
        Assert.False(Make("{}", paid: true).Item1.Shared);
    }

    [Fact]
    public async Task Tries_again_when_Google_is_busy_but_not_when_our_allowance_is_used_up()
    {
        var (g, f) = Make("""{"candidates":[{"content":{"parts":[{"text":"{}"}]},"finishReason":"STOP"}]}""");
        f.BusyFirst = 2;
        Assert.Equal(AiOutcome.Ok, (await g.AskAsync(Q, CancellationToken.None)).Outcome);
        Assert.Equal(3, f.Calls);
        var (g2, f2) = Make("{}", HttpStatusCode.TooManyRequests);
        Assert.Equal(AiOutcome.Busy, (await g2.AskAsync(Q, CancellationToken.None)).Outcome);
        Assert.Equal(1, f2.Calls);
        var (g3, f3) = Make("{}", HttpStatusCode.ServiceUnavailable);
        Assert.Equal(AiOutcome.Busy, (await g3.AskAsync(Q, CancellationToken.None)).Outcome);
        Assert.Equal(3, f3.Calls);
    }

    [Theory]
    [InlineData(200, """{"promptFeedback":{"blockReason":"SAFETY"}}""", AiOutcome.Refused)]
    [InlineData(200, """{"candidates":[{"finishReason":"SAFETY"}]}""", AiOutcome.Refused)]
    [InlineData(200, """{"candidates":[{"content":{"parts":[{"text":"{"}]},"finishReason":"MAX_TOKENS"}]}""", AiOutcome.Failed)]
    [InlineData(200, "{}", AiOutcome.Failed)]
    [InlineData(200, "not json", AiOutcome.Failed)]
    [InlineData(400, """{"error":{"message":"API key not valid."}}""", AiOutcome.Failed)]
    [InlineData(429, "{}", AiOutcome.Busy)]
    [InlineData(503, "{}", AiOutcome.Busy)]
    public async Task Other_answers_are_told_apart(int status, string body, AiOutcome expected) =>
        Assert.Equal(expected, (await Make(body, (HttpStatusCode)status).Item1.AskAsync(Q, CancellationToken.None)).Outcome);
}
