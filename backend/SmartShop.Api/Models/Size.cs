namespace SmartShop.Api.Models;

public sealed class Size
{
    public int Id { get; set; }
    public required string Value { get; set; }
    public required string SizeSystem { get; set; }
    public required string SizeType { get; set; }
    public ICollection<ProductVariant> ProductVariants { get; } = new List<ProductVariant>();
}