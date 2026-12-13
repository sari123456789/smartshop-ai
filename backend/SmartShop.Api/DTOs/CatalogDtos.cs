namespace SmartShop.Api.DTOs;

public sealed record CategoryDto(int Id, string NameHe, string Slug);
public sealed record ColorDto(int Id, string NameHe, string Slug, string HexCode);
public sealed record SizeDto(int Id, string Value, string SizeSystem, string SizeType);
public sealed record ProductVariantDto(int Id, string ColorNameHe, string ColorSlug, string ColorHexCode, string Size, string SizeSystem, string SizeType, string SKU, decimal Price, int StockQuantity);
public sealed record ProductCatalogDto(int Id, string Name, string Description, string CategoryNameHe, string CategorySlug, string TargetAudience, string[] Tags, string? ImagePath, IReadOnlyList<ProductVariantDto> Variants);