namespace SmartShop.Api.Models;

/// <summary>
/// One embedding per product, built from stable descriptive text only (no price or stock).
/// Stored as real[]; see docs/phase5-semantic-retrieval.md for why pgvector is not used yet.
/// </summary>
public sealed class ProductEmbedding
{
    public int ProductId { get; set; }
    public required float[] Embedding { get; set; }
    public int Dimensions { get; set; }
    public required string ModelId { get; set; }
    // SHA-256 of the embedded text; unchanged content is not re-embedded.
    public required string ContentHash { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public Product Product { get; set; } = null!;
}
