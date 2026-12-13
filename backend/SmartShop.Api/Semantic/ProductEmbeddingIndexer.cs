using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SmartShop.Api.Data;
using SmartShop.Api.Models;

namespace SmartShop.Api.Semantic;

public sealed record IndexReport(string ModelId, int Total, int Embedded, int Unchanged);

/// <summary>
/// Explicit, offline indexing (run with --index-embeddings). Never part of the search flow and never a public endpoint.
/// A product is re-embedded only if its descriptive content, the model ID or the dimensions changed.
/// </summary>
public sealed class ProductEmbeddingIndexer(SmartShopDbContext db, IEmbeddingProvider provider, TimeProvider time)
{
    // Only stable descriptive fields: price and stock change often and do not describe the product.
    public static string BuildContent(string name, string category, string description, IEnumerable<string> tags) =>
        $"{name}\n{category}\n{description}\n{string.Join(", ", tags)}";

    public static string Hash(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    public async Task<IndexReport> IndexAsync(CancellationToken cancellationToken)
    {
        var products = await db.Products.AsNoTracking()
            .OrderBy(product => product.Id)
            .Select(product => new { product.Id, product.Name, product.Description, Category = product.Category.NameHe, product.Tags })
            .ToListAsync(cancellationToken);
        var existing = await db.ProductEmbeddings.ToDictionaryAsync(embedding => embedding.ProductId, cancellationToken);

        var pending = products
            .Select(product => (product.Id, Content: BuildContent(product.Name, product.Category, product.Description, product.Tags)))
            .Select(item => (item.Id, item.Content, Hash: Hash(item.Content)))
            .Where(item => !existing.TryGetValue(item.Id, out var stored) || !IsCurrent(stored, item.Hash))
            .ToArray();

        if (pending.Length > 0)
        {
            var vectors = await provider.EmbedAsync(pending.Select(item => item.Content).ToArray(), EmbeddingTask.Document, cancellationToken);
            if (vectors.Count != pending.Length || vectors.Any(vector => vector.Length != provider.Dimensions))
            {
                throw new EmbeddingUnavailableException("The embedding provider returned an unexpected count or dimension.");
            }

            var now = time.GetUtcNow();
            for (var i = 0; i < pending.Length; i++)
            {
                if (!existing.TryGetValue(pending[i].Id, out var embedding))
                {
                    embedding = new ProductEmbedding { ProductId = pending[i].Id, Embedding = [], ModelId = "", ContentHash = "" };
                    db.ProductEmbeddings.Add(embedding);
                }
                embedding.Embedding = vectors[i];
                embedding.Dimensions = vectors[i].Length;
                embedding.ModelId = provider.ModelId;
                embedding.ContentHash = pending[i].Hash;
                embedding.UpdatedAt = now;
            }
            await db.SaveChangesAsync(cancellationToken);
        }

        return new IndexReport(provider.ModelId, products.Count, pending.Length, products.Count - pending.Length);
    }

    public bool IsCurrent(ProductEmbedding stored, string contentHash) =>
        stored.ContentHash == contentHash
        && stored.ModelId == provider.ModelId
        && stored.Dimensions == provider.Dimensions
        && stored.Embedding.Length == provider.Dimensions;
}
