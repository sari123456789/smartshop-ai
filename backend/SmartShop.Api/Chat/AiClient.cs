using System.Net.Http.Json;
using SmartShop.Api.Agent;

namespace SmartShop.Api.Chat;

public sealed record AiCallResult(AiChatResponse? Response, string? ErrorCode, string? AiMode)
{
    public bool IsSuccess => Response is not null;
}

public interface IAiClient
{
    Task<AiCallResult> ChatAsync(AiChatRequest request, CancellationToken cancellationToken);
}

public sealed class AiOptions
{
    public string BaseUrl { get; set; } = "http://127.0.0.1:8081";
    public int TimeoutSeconds { get; set; } = 90;
}

/// <summary>Typed HttpClient for the Python service's POST /agent/chat.</summary>
public sealed class HttpAiClient(HttpClient http, ILogger<HttpAiClient> logger) : IAiClient
{
    public async Task<AiCallResult> ChatAsync(AiChatRequest request, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await http.PostAsJsonAsync("/agent/chat", request, AgentJson.Options, cancellationToken);
            var body = await ReadBodyAsync(response, cancellationToken);
            if (response.IsSuccessStatusCode && body is not null && body.ResponseType != ResponseTypes.Error)
            {
                return new AiCallResult(body, null, body.AiMode);
            }
            logger.LogWarning("AI service returned {Status} ({ErrorCode}) for {RequestId}", (int)response.StatusCode, body?.ErrorCode, request.RequestId);
            return new AiCallResult(null, body?.ErrorCode ?? "ai_unavailable", body?.AiMode);
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new AiCallResult(null, "timeout", null);
        }
        catch (HttpRequestException exception)
        {
            logger.LogWarning("AI service unreachable for {RequestId}: {Error}", request.RequestId, exception.GetType().Name);
            return new AiCallResult(null, "ai_unavailable", null);
        }
    }

    private static async Task<AiChatResponse?> ReadBodyAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<AiChatResponse>(AgentJson.Options, cancellationToken);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
