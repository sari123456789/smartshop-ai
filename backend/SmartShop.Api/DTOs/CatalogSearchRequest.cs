using System.ComponentModel;
using System.ComponentModel.DataAnnotations;

namespace SmartShop.Api.DTOs;

public sealed class CatalogSearchRequest : IValidatableObject
{
    [Description("Category slug, for example shoes, shirts, skirts, coats, or bags.")]
    public string? Category { get; init; }
    [Description("Exact color slug, for example white or black.")]
    public string? Color { get; init; }
    [Description("Exact size value, for example 38, M, or One Size.")]
    public string? Size { get; init; }
    [Description("Size type, for example footwear, clothing, or bag.")]
    public string? SizeType { get; init; }
    [Description("Size system, for example EU or INT.")]
    public string? SizeSystem { get; init; }
    [Description("Target audience, for example women, men, or unisex.")]
    public string? TargetAudience { get; init; }
    [Description("Optional inclusive minimum variant price, from 0 to 1,000,000.")]
    public decimal? MinPrice { get; init; }
    [Description("Optional inclusive maximum variant price, from 0 to 1,000,000.")]
    public decimal? MaxPrice { get; init; }
    [Description("Maximum number of products to return, from 1 to 100. Defaults to 40.")]
    [Range(1, 100)]
    public int Limit { get; init; } = 40;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (MinPrice.HasValue && (MinPrice < 0 || MinPrice > 1_000_000m))
        {
            yield return new ValidationResult("MinPrice must be between 0 and 1,000,000.", [nameof(MinPrice)]);
        }
        if (MaxPrice.HasValue && (MaxPrice < 0 || MaxPrice > 1_000_000m))
        {
            yield return new ValidationResult("MaxPrice must be between 0 and 1,000,000.", [nameof(MaxPrice)]);
        }
        if (Limit is < 1 or > 100)
        {
            yield return new ValidationResult("Limit must be between 1 and 100.", [nameof(Limit)]);
        }
        if (MinPrice.HasValue && MaxPrice.HasValue && MinPrice > MaxPrice)
        {
            yield return new ValidationResult("MinPrice must be less than or equal to MaxPrice.", [nameof(MinPrice), nameof(MaxPrice)]);
        }
    }
}