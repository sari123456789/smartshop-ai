using Microsoft.EntityFrameworkCore;
using SmartShop.Api.Data;
using SmartShop.Api.DTOs;
using SmartShop.Api.Mcp;

namespace SmartShop.Api.Agent;

public static class VariantStatus
{
    public const string Found = "found";
    public const string NotFound = "not_found";
    public const string InactiveProduct = "inactive_product";
    public const string InactiveVariant = "inactive_variant";
    public const string OutOfStock = "out_of_stock";
}

/// <summary>Reads current catalog facts for one exact variant (moved from the Phase 2 MCP tool).</summary>
public static class VariantLookup
{
    public static async Task<VariantDetailsResult> FindAsync(SmartShopDbContext db, int variantId, CancellationToken cancellationToken)
    {
        var row = await db.ProductVariants.AsNoTracking()
            .Where(variant => variant.Id == variantId)
            .Select(variant => new
            {
                variant.Id,
                variant.IsActive,
                variant.StockQuantity,
                variant.Price,
                variant.SKU,
                ColorNameHe = variant.Color.NameHe,
                ColorSlug = variant.Color.Slug,
                ColorHexCode = variant.Color.HexCode,
                SizeValue = variant.Size.Value,
                variant.Size.SizeSystem,
                variant.Size.SizeType,
                variant.ProductId,
                ProductIsActive = variant.Product.IsActive,
                ProductName = variant.Product.Name,
                ProductDescription = variant.Product.Description,
                variant.Product.TargetAudience,
                variant.Product.Tags,
                variant.Product.ImagePath,
                CategoryNameHe = variant.Product.Category.NameHe,
                CategorySlug = variant.Product.Category.Slug
            })
            .SingleOrDefaultAsync(cancellationToken);

        if (row is null)
        {
            return new VariantDetailsResult(VariantStatus.NotFound, null, null);
        }

        var variantDto = new ProductVariantDto(row.Id, row.ColorNameHe, row.ColorSlug, row.ColorHexCode, row.SizeValue,
            row.SizeSystem, row.SizeType, row.SKU, row.Price, row.StockQuantity);
        var productDto = new ProductCatalogDto(row.ProductId, row.ProductName, row.ProductDescription, row.CategoryNameHe,
            row.CategorySlug, row.TargetAudience, row.Tags, row.ImagePath, [variantDto]);
        var status = !row.ProductIsActive
            ? VariantStatus.InactiveProduct
            : !row.IsActive
                ? VariantStatus.InactiveVariant
                : row.StockQuantity == 0
                    ? VariantStatus.OutOfStock
                    : VariantStatus.Found;

        return new VariantDetailsResult(status, productDto, variantDto);
    }

    public static bool Matches(ProductCatalogDto product, ProductVariantDto variant, SearchFilters filters) =>
        filters.IncludesCategory(product.CategorySlug)
        && (filters.TargetAudience is null || CatalogVocabulary.AudienceIncludes(filters.TargetAudience, product.TargetAudience))
        && (filters.Color is null || variant.ColorSlug == filters.Color)
        && (filters.Size is null || variant.Size == filters.Size)
        && (filters.SizeType is null || variant.SizeType == filters.SizeType)
        && (filters.SizeSystem is null || variant.SizeSystem == filters.SizeSystem)
        && (filters.MinPrice is null || variant.Price >= filters.MinPrice)
        && (filters.MaxPrice is null || variant.Price <= filters.MaxPrice);

    public static SearchFilters ToFilters(CatalogSearchRequest request) => new()
    {
        Categories = (request.Categories ?? []).Append(request.Category).OfType<string>().ToArray(),
        Color = request.Color,
        Size = request.Size,
        SizeType = request.SizeType,
        SizeSystem = request.SizeSystem,
        TargetAudience = request.TargetAudience,
        MinPrice = request.MinPrice,
        MaxPrice = request.MaxPrice
    };
}
