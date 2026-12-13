namespace SmartShop.Api.Models;

public sealed class Category
{
    public int Id { get; set; }
    public required string NameHe { get; set; }
    public required string Slug { get; set; }
    public ICollection<Product> Products { get; } = new List<Product>();
}