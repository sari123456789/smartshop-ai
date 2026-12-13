namespace SmartShop.Api.Models;

public sealed class Color
{
    public int Id { get; set; }
    public required string NameHe { get; set; }
    public required string Slug { get; set; }
    public required string HexCode { get; set; }
    public ICollection<ProductVariant> ProductVariants { get; } = new List<ProductVariant>();
}