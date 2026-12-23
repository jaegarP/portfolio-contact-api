using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace ContactApi.Core.Ops;

/// <summary>
/// Asks Google's Gemini. The key comes from the "GeminiApiKey" app setting only, and is sent in a header so it is never part of an address.
///
/// Free use (the default) costs nothing as long as the key's Google project has no billing account. Google's terms for free use say it may
/// read and learn from what is sent, that personal or confidential information must not be sent, and that people in the EEA, the UK and
/// Switzerland can't be offered it. <see cref="Shared"/> turns on the rules in AiService that keep to that.
/// Setting "GeminiPaid" to "true" says the project has billing on, where Google doesn't learn from what is sent.
///
/// Neither the question nor the answer is written to the logs.
/// </summary>
public sealed class GeminiGateway(HttpClient http, string apiKey, string? modelId, bool paid, ILogger logger, int retryMs = 1200) : IAiModel
{
    public const string DefaultModel = "gemini-3.5-flash-lite";
    private readonly string _model = string.IsNullOrWhiteSpace(modelId) ? DefaultModel : modelId.Trim();

    public string Name => "gemini";
    public bool Shared => !paid;

    /// <summary>
    /// US dollars per million tokens (in, out) at Google's paid prices. Counted even on the free tier, where nothing is charged:
    /// if billing is ever switched on by accident, the daily limit still protects the bill.
    /// </summary>
    private (decimal In, decimal Out) Price => _model is DefaultModel ? (0.30m, 2.50m) : (1.50m, 7.50m);

    public decimal MostUsd(AiAsk ask) =>
        ((ask.System.Length + ask.User.Length + ask.Schema.Length) / 3m * Price.In + ask.MaxTokens * Price.Out) / 1_000_000m;

    /// <summary>
    /// The free service is often busy for a second or two (a 5xx answer), so try up to three times before telling the person.
    /// A 429 means our own allowance is used up: trying again would only use more of it.
    /// </summary>
    public async Task<AiReply> AskAsync(AiAsk ask, CancellationToken ct)
    {
        for (var go = 1; ; go++)
        {
            var (reply, again) = await OnceAsync(ask, ct);
            if (!again || go == 3) return reply;
            await Task.Delay(retryMs * go, ct);
        }
    }

    private async Task<(AiReply Reply, bool Again)> OnceAsync(AiAsk ask, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"https://generativelanguage.googleapis.com/v1beta/models/{Uri.EscapeDataString(_model)}:generateContent");
            req.Headers.Add("x-goog-api-key", apiKey);
            req.Content = JsonContent.Create(new JsonObject
            {
                ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = ask.System }) },
                ["contents"] = new JsonArray(new JsonObject { ["role"] = "user", ["parts"] = new JsonArray(new JsonObject { ["text"] = ask.User }) }),
                ["generationConfig"] = new JsonObject
                {
                    ["responseMimeType"] = "application/json",
                    ["responseJsonSchema"] = JsonNode.Parse(ask.Schema),
                    ["maxOutputTokens"] = ask.MaxTokens,
                    // The jobs are short and simple. "LOW" is the one level every current Gemini model accepts.
                    ["thinkingConfig"] = new JsonObject { ["thinkingLevel"] = _model.Contains("lite", StringComparison.Ordinal) ? "MINIMAL" : "LOW" },
                },
            });
            using var res = await http.SendAsync(req, timeout.Token);
            if (res.StatusCode == HttpStatusCode.TooManyRequests || (int)res.StatusCode >= 500)
            {
                logger.LogWarning("Gemini is busy or its free allowance is used up ({Status}).", (int)res.StatusCode);
                return (new(AiOutcome.Busy, null, 0), (int)res.StatusCode >= 500);
            }
            var text = await res.Content.ReadAsStringAsync(timeout.Token);
            if (!res.IsSuccessStatusCode)
            {
                logger.LogError("Gemini refused the request ({Status}). Check the GeminiApiKey and GeminiModel settings. {Message}", (int)res.StatusCode, ErrorText(text));
                return (new(AiOutcome.Failed, null, 0), false);
            }
            return (Read(text), false);
        }
        // It may have been answered after we stopped waiting, so count it in full.
        catch (OperationCanceledException) { return (new(AiOutcome.Busy, null, MostUsd(ask)), false); }
        catch (HttpRequestException) { return (new(AiOutcome.Busy, null, 0), true); }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException) { logger.LogWarning("Gemini's reply could not be read."); return (new(AiOutcome.Failed, null, 0), false); }
    }

    private AiReply Read(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var r = doc.RootElement;
        int Count(string name) => r.TryGetProperty("usageMetadata", out var u) && u.TryGetProperty(name, out var n) && n.TryGetInt32(out var v) ? v : 0;
        var usd = (Count("promptTokenCount") * Price.In + (Count("candidatesTokenCount") + Count("thoughtsTokenCount")) * Price.Out) / 1_000_000m;

        if (r.TryGetProperty("promptFeedback", out var f) && f.TryGetProperty("blockReason", out _)) return new(AiOutcome.Refused, null, usd);
        if (!r.TryGetProperty("candidates", out var cs) || cs.GetArrayLength() == 0) return new(AiOutcome.Failed, null, usd);
        var c = cs[0];
        var why = c.TryGetProperty("finishReason", out var fr) ? fr.GetString() : null;
        if (why is "SAFETY" or "PROHIBITED_CONTENT" or "BLOCKLIST" or "SPII" or "RECITATION") return new(AiOutcome.Refused, null, usd);
        if (why != "STOP") { logger.LogWarning("AI reply was not usable: {Stop}", why); return new(AiOutcome.Failed, null, usd); }
        var answer = string.Concat(c.GetProperty("content").GetProperty("parts").EnumerateArray()
            .Where(p => !(p.TryGetProperty("thought", out var t) && t.ValueKind == JsonValueKind.True))
            .Select(p => p.TryGetProperty("text", out var t) ? t.GetString() : ""));
        return answer.Length == 0 ? new(AiOutcome.Failed, null, usd) : new(AiOutcome.Ok, answer, usd);
    }

    private static string ErrorText(string body)
    {
        try { using var d = JsonDocument.Parse(body); var m = d.RootElement.GetProperty("error").GetProperty("message").GetString() ?? ""; return m.Length > 200 ? m[..200] : m; }
        catch (Exception e) when (e is JsonException or InvalidOperationException or KeyNotFoundException) { return ""; }
    }
}
