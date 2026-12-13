namespace SmartShop.Api.Models;

public sealed class Product
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public required string Description { get; set; }
    public int CategoryId { get; set; }
    public required string TargetAudience { get; set; }
    public string[] Tags { get; set; } = [];
    public string? ImagePath { get; set; }
    public bool IsActive { get; set; } = true;
    public Category Category { get; set; } = null!;
    public ICollection<ProductVariant> Variants { get; } = new List<ProductVariant>();
}