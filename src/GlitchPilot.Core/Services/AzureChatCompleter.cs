using System.Diagnostics;
using Azure;
using Azure.AI.OpenAI;
using GlitchPilot.Core.Configuration;
using GlitchPilot.Core.Models;
using Microsoft.Extensions.Logging;
using OpenAI.Chat;

namespace GlitchPilot.Core.Services;

public sealed class AzureChatCompleter : IChatCompleter
{
    private readonly ChatClient _chat;
    private readonly ILogger<AzureChatCompleter> _log;

    public AzureChatCompleter(ILogger<AzureChatCompleter> log)
    {
        _log = log;
        var aoai = new AzureOpenAIClient(
            new Uri(EnvironmentConfig.OpenAiEndpoint),
            new AzureKeyCredential(EnvironmentConfig.OpenAiApiKey));
        _chat = aoai.GetChatClient(EnvironmentConfig.OpenAiModel);
    }

    public async Task<string> CompleteAsync(string systemInstruction, string userPrompt, CancellationToken ct = default)
    {
        var call = new AiCall { At = DateTimeOffset.UtcNow, Purpose = AiCallLog.CurrentPurpose };
        var watch = Stopwatch.StartNew();
        try
        {
            // No temperature / ResponseFormat / max_tokens: not supported by all deployments (e.g. gpt-5-mini).
            var completion = (await _chat.CompleteChatAsync(
                [new SystemChatMessage(systemInstruction), new UserChatMessage(userPrompt)],
                cancellationToken: ct)).Value;

            call.Model = completion.Model;
            call.FinishReason = completion.FinishReason.ToString();
            call.InputTokens = completion.Usage?.InputTokenCount;
            call.OutputTokens = completion.Usage?.OutputTokenCount;
            call.ReasoningTokens = completion.Usage?.OutputTokenDetails?.ReasoningTokenCount;
            call.Response = completion.Content.Count > 0 ? completion.Content[0].Text : "";
            return call.Response;
        }
        catch (Exception ex)
        {
            call.Error = $"{ex.GetType().Name}: {ex.Message}";
            throw;
        }
        finally
        {
            call.DurationMs = watch.ElapsedMilliseconds;
            AiCallLog.Record(call);
            _log.LogInformation("AI call {Purpose}: {Model}, {In} in / {Out} out ({Reasoning} reasoning) tokens, {Ms} ms, finish {Finish}{Error}",
                call.Purpose, call.Model ?? EnvironmentConfig.OpenAiModel, call.InputTokens, call.OutputTokens,
                call.ReasoningTokens, call.DurationMs, call.FinishReason ?? "-", call.Error is null ? "" : $", error {call.Error}");
        }
    }
}
