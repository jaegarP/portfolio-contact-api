using System.Text.Json;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta.Messages;
using ContactApi.Core.Ops;
using Microsoft.Extensions.Logging;

namespace ContactApi.Services;

/// <summary>
/// Asks Claude through Anthropic's official library. The key comes from the "AnthropicApiKey" app setting only.
/// Neither the question nor the answer is written to the logs.
/// </summary>
public sealed class ClaudeGateway(string apiKey, string? modelId, ILogger<ClaudeGateway> logger) : IAiModel
{
    public const string DefaultModel = "claude-opus-5-6";
    private readonly AnthropicClient _client = new() { ApiKey = apiKey, MaxRetries = 1, Timeout = TimeSpan.FromSeconds(45) };
    private readonly string _model = string.IsNullOrWhiteSpace(modelId) ? DefaultModel : modelId.Trim();

    /// <summary>US dollars per million tokens (in, out). An unknown model is counted at the dearest price, so the daily limit still holds.</summary>
    private (decimal In, decimal Out) Price => _model switch
    {
        "claude-opus-5-6" => (4m, 20m),
        "claude-sonnet-5-6" => (2m, 10m),
        "claude-haiku-5-5" => (0.10m, 0.50m),
        _ => (10m, 50m),
    };
    /// <summary>When Claude declines by mistake, Anthropic can answer with a recommended second model in the same call. Haiku doesn't offer this.</summary>
    private bool HasFallback => !_model.Contains("haiku", StringComparison.Ordinal);

    // About 3 letters a token is on the high side for English; the second model can cost a little more than the first.
    public decimal MostUsd(AiAsk ask) =>
        ((ask.System.Length + ask.User.Length + ask.Schema.Length) / 3m * Price.In + ask.MaxTokens * Price.Out) / 1_000_000m * (HasFallback ? 2.3m : 1m);

    public async Task<AiReply> AskAsync(AiAsk ask, CancellationToken ct)
    {
        try
        {
            var schema = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(ask.Schema)!;
            var p = new MessageCreateParams
            {
                Model = _model,
                MaxTokens = ask.MaxTokens,
                System = ask.System,
                Messages = [new BetaUserMessageParam { Content = ask.User }],
                OutputConfig = new BetaOutputConfig { Effort = Effort.Low, Format = new BetaJsonOutputFormat { Schema = schema } },
            };
            if (HasFallback) p = p with { Betas = ["server-side-fallback-2026-07-01"], Fallbacks = new Default() };

            var r = await _client.Beta.Messages.Create(p, ct);
            var usd = (r.Usage.InputTokens * Price.In + r.Usage.OutputTokens * Price.Out) / 1_000_000m;
            var stop = r.StopReason?.Raw();
            if (stop == "refusal") return new(AiOutcome.Refused, null, usd);
            if (stop != "end_turn") { logger.LogWarning("AI reply was not usable: {Stop}", stop); return new(AiOutcome.Failed, null, usd); }
            string? text = null;
            foreach (var b in r.Content) if (b.TryPickText(out var t)) text = t.Text;
            return text is null ? new(AiOutcome.Failed, null, usd) : new(AiOutcome.Ok, text, usd);
        }
        catch (AnthropicRateLimitException) { return new(AiOutcome.Busy, null, 0); }
        catch (Anthropic5xxException) { return new(AiOutcome.Busy, null, 0); }
        catch (AnthropicUnauthorizedException) { logger.LogError("The Anthropic key was refused. Check the AnthropicApiKey setting."); return new(AiOutcome.Failed, null, 0); }
        catch (AnthropicServiceException e) { logger.LogError("AI request failed: {Kind} {Message}", e.GetType().Name, e.Message); return new(AiOutcome.Failed, null, 0); }
        catch (AnthropicIOException) { return new(AiOutcome.Busy, null, 0); }
        // It may have been answered (and charged) after we stopped waiting, so count it in full.
        catch (OperationCanceledException) { return new(AiOutcome.Busy, null, MostUsd(ask)); }
    }
}
