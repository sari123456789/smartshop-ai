using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace SmartShop.Api.Semantic;

public enum EmbeddingTask
{
    Document,
    Query
}

public interface IEmbeddingProvider
{
    /// <summary>Identifies model and version; vectors from different IDs are never compared.</summary>
    string ModelId { get; }
    int Dimensions { get; }
    Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, EmbeddingTask task, CancellationToken cancellationToken);
}

/// <summary>The embedding service could not produce vectors. Never answered with mock vectors instead.</summary>
public sealed class EmbeddingUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class EmbeddingOptions
{
    // Must be set explicitly: "mock" (tests/development) or "vertex". Anything else disables semantic ranking.
    public string? Mode { get; set; }
    public string VertexModel { get; set; } = "text-multilingual-embedding-002";
    public int Dimensions { get; set; } = 768;
    public string? Project { get; set; }
    public string Location { get; set; } = "us-central1";
    public string? VertexEndpoint { get; set; }
    public int TimeoutSeconds { get; set; } = 20;
    // Share of the normalized cosine score in the hybrid ranking; the rest is lexical term coverage.
    // Calibrated on eval/search-quality.json (see eval/README.md): every weight from 0.1 to 0.7 reached the
    // best measured P@3/R@3; 0.4 is the middle of that plateau. 1.0 = cosine only (the previous behaviour).
    public double HybridSemanticWeight { get; set; } = 0.4;
}

public sealed class DisabledEmbeddingProvider : IEmbeddingProvider
{
    public string ModelId => "disabled";
    public int Dimensions => 0;

    public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, EmbeddingTask task, CancellationToken cancellationToken) =>
        throw new EmbeddingUnavailableException("Embeddings:Mode is not configured.");
}

/// <summary>
/// Deterministic test provider: feature-hashed word and character-trigram counts, L2-normalized.
/// It measures lexical overlap only. It is NOT a trained semantic model and says nothing about retrieval quality.
/// </summary>
public sealed partial class MockEmbeddingProvider : IEmbeddingProvider
{
    public const int MockDimensions = 256;

    public string ModelId => "mock-lexical-hash-v1";
    public int Dimensions => MockDimensions;

    public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, EmbeddingTask task, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<float[]>>(texts.Select(Embed).ToArray());

    private static float[] Embed(string text)
    {
        var vector = new float[MockDimensions];
        foreach (Match word in Words().Matches(text.ToLowerInvariant()))
        {
            Add(vector, "w:" + word.Value, 2f);
            var padded = $" {word.Value} ";
            for (var i = 0; i + 3 <= padded.Length; i++)
            {
                Add(vector, "t:" + padded.Substring(i, 3), 1f);
            }
        }
        return CosineSimilarity.Normalize(vector);
    }

    private static void Add(float[] vector, string feature, float weight)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(feature));
        vector[BitConverter.ToUInt32(hash, 0) % MockDimensions] += weight;
    }

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Words();
}

public static class CosineSimilarity
{
    public static double Compute(float[] a, float[] b)
    {
        if (a.Length != b.Length)
        {
            throw new ArgumentException("Vectors must have the same dimensions.");
        }
        double dot = 0, normA = 0, normB = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            normA += a[i] * a[i];
            normB += b[i] * b[i];
        }
        return normA == 0 || normB == 0 ? 0 : dot / (Math.Sqrt(normA) * Math.Sqrt(normB));
    }

    public static float[] Normalize(float[] vector)
    {
        var norm = Math.Sqrt(vector.Sum(value => (double)value * value));
        return norm == 0 ? vector : vector.Select(value => (float)(value / norm)).ToArray();
    }
}
