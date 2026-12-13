using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Google.Apis.Auth.OAuth2;
using Microsoft.Extensions.Options;

namespace SmartShop.Api.Semantic;

public interface IAccessTokenSource
{
    Task<string> GetTokenAsync(CancellationToken cancellationToken);
}

/// <summary>Application Default Credentials (gcloud ADC locally, the service account on Cloud Run).</summary>
public sealed class AdcAccessTokenSource : IAccessTokenSource
{
    private const string CloudPlatformScope = "https://www.googleapis.com/auth/cloud-platform";

    public async Task<string> GetTokenAsync(CancellationToken cancellationToken)
    {
        var credential = (await GoogleCredential.GetApplicationDefaultAsync(cancellationToken)).CreateScoped(CloudPlatformScope);
        return await ((ITokenAccess)credential).GetAccessTokenForRequestAsync(cancellationToken: cancellationToken);
    }
}

/// <summary>
/// Vertex AI text embeddings via the publisher-model :predict API (shape verified against the official
/// google-genai SDK mapping): instances[].content/task_type, parameters.outputDimensionality,
/// response predictions[].embeddings.values.
/// </summary>
public sealed class VertexEmbeddingProvider(HttpClient http, IAccessTokenSource tokens, IOptions<EmbeddingOptions> options, ILogger<VertexEmbeddingProvider> logger) : IEmbeddingProvider
{
    // Conservative batch size; documented limits differ per model.
    private const int BatchSize = 5;
    private readonly EmbeddingOptions _options = options.Value;

    public string ModelId => $"vertex:{_options.VertexModel}";
    public int Dimensions => _options.Dimensions;

    public async Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, EmbeddingTask task, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(_options.Project))
        {
            throw new EmbeddingUnavailableException("Embeddings:Project is required in vertex mode.");
        }

        var results = new List<float[]>(texts.Count);
        foreach (var batch in texts.Chunk(BatchSize))
        {
            results.AddRange(await PredictAsync(batch, task, cancellationToken));
        }
        return results;
    }

    private async Task<IReadOnlyList<float[]>> PredictAsync(string[] texts, EmbeddingTask task, CancellationToken cancellationToken)
    {
        var endpoint = _options.VertexEndpoint ?? $"https://{_options.Location}-aiplatform.googleapis.com";
        var url = $"{endpoint}/v1/projects/{_options.Project}/locations/{_options.Location}/publishers/google/models/{_options.VertexModel}:predict";
        var taskType = task == EmbeddingTask.Document ? "RETRIEVAL_DOCUMENT" : "RETRIEVAL_QUERY";
        var body = new PredictRequest(
            texts.Select(text => new PredictInstance(text, taskType)).ToArray(),
            new PredictParameters(_options.Dimensions, AutoTruncate: false));

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await tokens.GetTokenAsync(cancellationToken));
            using var response = await http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                // Status only: response bodies may echo request content.
                logger.LogWarning("Vertex embeddings returned HTTP {Status}", (int)response.StatusCode);
                throw new EmbeddingUnavailableException($"Vertex embeddings returned HTTP {(int)response.StatusCode}.");
            }
            var payload = await response.Content.ReadFromJsonAsync<PredictResponse>(cancellationToken);
            var vectors = payload?.Predictions?.Select(prediction => prediction.Embeddings?.Values).ToArray();
            if (vectors is null || vectors.Length != texts.Length || vectors.Any(vector => vector is null || vector.Length != _options.Dimensions))
            {
                throw new EmbeddingUnavailableException("Vertex embeddings returned an unexpected count or dimension.");
            }
            return vectors!;
        }
        catch (EmbeddingUnavailableException)
        {
            throw;
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or IOException)
        {
            throw new EmbeddingUnavailableException($"Vertex embeddings failed: {exception.GetType().Name}.", exception);
        }
    }

    private sealed record PredictRequest(PredictInstance[] Instances, PredictParameters Parameters);
    private sealed record PredictInstance(
        [property: JsonPropertyName("content")] string Content,
        [property: JsonPropertyName("task_type")] string TaskType);
    private sealed record PredictParameters(
        [property: JsonPropertyName("outputDimensionality")] int OutputDimensionality,
        [property: JsonPropertyName("autoTruncate")] bool AutoTruncate);
    private sealed record PredictResponse([property: JsonPropertyName("predictions")] Prediction[]? Predictions);
    private sealed record Prediction([property: JsonPropertyName("embeddings")] PredictionEmbeddings? Embeddings);
    private sealed record PredictionEmbeddings([property: JsonPropertyName("values")] float[]? Values);
}
