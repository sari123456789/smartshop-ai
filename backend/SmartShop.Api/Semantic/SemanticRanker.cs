using Microsoft.EntityFrameworkCore;
using SmartShop.Api.Data;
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

public sealed record RankedProduct(ProductCatalogDto Product, double? Score);

public sealed record RankingResult(string Status, IReadOnlyList<RankedProduct> Products, IReadOnlyList<int> MissingEmbeddingProductIds);

/// <summary>
/// Ranks products that ALREADY passed every hard filter. It can only reorder candidates, never add any.
/// Scores are cosine similarities between vectors: a relative ordering signal, not a calibrated
/// probability and not evidence that a product has a given attribute.
/// </summary>
public sealed class SemanticRanker(SmartShopDbContext db, IEmbeddingProvider provider)
{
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

        var query = (await provider.EmbedAsync([BuildQuery(preferences)], EmbeddingTask.Query, cancellationToken)).Single();
        if (query.Length != provider.Dimensions)
        {
            throw new EmbeddingUnavailableException("The query embedding has unexpected dimensions.");
        }

        var ranked = candidates
            .Where(product => stored.ContainsKey(product.Id))
            .Select(product => new RankedProduct(product, Math.Round(CosineSimilarity.Compute(query, stored[product.Id]), 4)))
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Product.Id) // stable tie-break
            .Concat(candidates.Where(product => !stored.ContainsKey(product.Id)).Select(product => new RankedProduct(product, null)))
            .ToArray();

        return new RankingResult(missing.Length == 0 ? RankingStatus.Semantic : RankingStatus.PartialMissingEmbeddings, ranked, missing);
    }
}
