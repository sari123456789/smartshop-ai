using Microsoft.EntityFrameworkCore;
using SmartShop.Api.Data;
using Microsoft.Extensions.Options;
using SmartShop.Api.DTOs;

namespace SmartShop.Api.Semantic;

public static class RankingStatus
{
    public const string None = "none";
    public const string Semantic = "semantic";
    public const string PartialMissingEmbeddings = "semantic_partial_missing_embeddings";
    public const string MissingEmbeddings = "unranked_missing_embeddings";
    public const string NoCandidates = "no_candidates";
}

// Score orders the candidates: the hybrid of SemanticScore (cosine) and LexicalScore (term coverage).
public sealed record RankedProduct(ProductCatalogDto Product, double? Score, double? SemanticScore = null, double? LexicalScore = null);

// EmbeddingMs: זמן קריאת ה-Embedding של השאילתה בלבד (Vertex), לאבחון זמני תגובה. 0 כשלא בוצעה קריאה.
public sealed record RankingResult(string Status, IReadOnlyList<RankedProduct> Products, IReadOnlyList<int> MissingEmbeddingProductIds, long EmbeddingMs = 0);

/// <summary>
/// Ranks products that ALREADY passed every hard filter. It can only reorder candidates, never add any.
/// Scores are relative ordering signals, not calibrated probabilities and not evidence that a product
/// has a given attribute. Cosine similarity alone mostly reflects the topic ("shoes") rather than the
/// attribute, so it is blended with lexical coverage of the preference terms (weight calibrated offline,
/// see eval/README.md).
/// </summary>
public sealed class SemanticRanker(SmartShopDbContext db, IEmbeddingProvider provider, IOptions<EmbeddingOptions>? options = null)
{
    private readonly double _semanticWeight = Math.Clamp((options?.Value ?? new EmbeddingOptions()).HybridSemanticWeight, 0d, 1d);

    public static string ProductText(ProductCatalogDto product) =>
        $"{product.Name} {product.CategoryNameHe} {product.Description} {string.Join(' ', product.Tags)}";

    public static string BuildQuery(IReadOnlyDictionary<string, string> preferences) =>
        string.Join(" ", preferences.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value));

    public async Task<RankingResult> RankAsync(IReadOnlyList<ProductCatalogDto> candidates, IReadOnlyDictionary<string, string> preferences, CancellationToken cancellationToken)
    {
        if (candidates.Count == 0)
        {
            return new RankingResult(RankingStatus.NoCandidates, [], []);
        }

        var ids = candidates.Select(product => product.Id).ToArray();
        // Vectors from another model or dimension are treated as missing, never compared.
        var stored = (await db.ProductEmbeddings.AsNoTracking()
                .Where(embedding => ids.Contains(embedding.ProductId) && embedding.ModelId == provider.ModelId && embedding.Dimensions == provider.Dimensions)
                .Select(embedding => new { embedding.ProductId, embedding.Embedding })
                .ToListAsync(cancellationToken))
            .Where(embedding => embedding.Embedding.Length == provider.Dimensions)
            .ToDictionary(embedding => embedding.ProductId, embedding => embedding.Embedding);
        var missing = ids.Where(id => !stored.ContainsKey(id)).ToArray();

        if (stored.Count == 0)
        {
            return new RankingResult(RankingStatus.MissingEmbeddings, candidates.Select(product => new RankedProduct(product, null)).ToArray(), missing);
        }

        var embeddingStarted = System.Diagnostics.Stopwatch.GetTimestamp();
        var query = (await provider.EmbedAsync([BuildQuery(preferences)], EmbeddingTask.Query, cancellationToken)).Single();
        var embeddingMs = (long)System.Diagnostics.Stopwatch.GetElapsedTime(embeddingStarted).TotalMilliseconds;
        if (query.Length != provider.Dimensions)
        {
            throw new EmbeddingUnavailableException("The query embedding has unexpected dimensions.");
        }

        var embedded = candidates.Where(product => stored.ContainsKey(product.Id)).ToArray();
        var cosine = embedded.ToDictionary(product => product.Id, product => CosineSimilarity.Compute(query, stored[product.Id]));
        var lexical = LexicalScores(embedded, preferences);
        var (low, high) = (cosine.Values.Min(), cosine.Values.Max());

        var ranked = embedded
            .Select(product =>
            {
                // Min-max within this candidate set: only the relative order of cosine values is meaningful.
                var semantic = high > low ? (cosine[product.Id] - low) / (high - low) : 0d;
                var hybrid = _semanticWeight * semantic + (1 - _semanticWeight) * lexical[product.Id];
                return new RankedProduct(product, Math.Round(hybrid, 4), Math.Round(cosine[product.Id], 4), Math.Round(lexical[product.Id], 4));
            })
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Product.Id) // stable tie-break
            .Concat(candidates.Where(product => !stored.ContainsKey(product.Id)).Select(product => new RankedProduct(product, null)))
            .ToArray();

        return new RankingResult(missing.Length == 0 ? RankingStatus.Semantic : RankingStatus.PartialMissingEmbeddings, ranked, missing, embeddingMs);
    }

    private static Dictionary<int, double> LexicalScores(IReadOnlyList<ProductCatalogDto> products, IReadOnlyDictionary<string, string> preferences)
    {
        var terms = LexicalMatcher.ContentTerms(string.Join(' ', preferences.Values));
        var documents = products.ToDictionary(product => product.Id, product => LexicalMatcher.AffirmedWords(ProductText(product)));
        var idf = LexicalMatcher.InverseDocumentFrequency(terms, documents.Values.ToArray());
        return documents.ToDictionary(pair => pair.Key, pair => LexicalMatcher.Score(terms, pair.Value, idf));
    }
}
