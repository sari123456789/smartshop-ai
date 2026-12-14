using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;
using SmartShop.Api.Data;
using SmartShop.Api.DTOs;
using SmartShop.Api.Models;

namespace SmartShop.Api.Services;

public sealed class CatalogService(SmartShopDbContext db) : ICatalogService
{
    public async Task<IReadOnlyList<ProductCatalogDto>> SearchAsync(CatalogSearchRequest request, CancellationToken cancellationToken)
    {
        var (products, variants) = Matching(request);
        var productRows = await products
            .OrderBy(product => product.Name)
            .ThenBy(product => product.Id)
            .Skip(request.Offset)
            .Take(request.Limit)
            .Select(product => new ProductRow(
                product.Id,
                product.Name,
                product.Description,
                product.Category.NameHe,
                product.Category.Slug,
                product.TargetAudience,
                product.Tags,
                product.ImagePath))
            .ToListAsync(cancellationToken);
        var productsWithVariants = await BuildProductsAsync(productRows, variants, cancellationToken);
        return productsWithVariants.Where(product => product.Variants.Count > 0).ToArray();
    }

    public Task<int> CountAsync(CatalogSearchRequest request, CancellationToken cancellationToken) =>
        Matching(request).Products.CountAsync(cancellationToken);

    // שאילתת הסינון המשותפת לחיפוש ולספירה, כדי ששתיהן יסכימו תמיד על אותה קבוצת מוצרים:
    // מוצרים שיש להם לפחות וריאנט אחד שעובר את כל המסננים, יחד עם שאילתת הווריאנטים עצמה.
    private (IQueryable<Product> Products, IQueryable<ProductVariant> Variants) Matching(CatalogSearchRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Validator.ValidateObject(request, new ValidationContext(request), validateAllProperties: true);

        var variants = db.ProductVariants.AsNoTracking()
            .Where(variant => variant.IsActive && variant.StockQuantity > 0);

        if (!string.IsNullOrWhiteSpace(request.Color))
        {
            variants = variants.Where(variant => variant.Color.Slug == request.Color);
        }
        if (!string.IsNullOrWhiteSpace(request.Size))
        {
            variants = variants.Where(variant => variant.Size.Value == request.Size);
        }
        if (!string.IsNullOrWhiteSpace(request.SizeType))
        {
            variants = variants.Where(variant => variant.Size.SizeType == request.SizeType);
        }
        if (!string.IsNullOrWhiteSpace(request.SizeSystem))
        {
            variants = variants.Where(variant => variant.Size.SizeSystem == request.SizeSystem);
        }
        if (request.MinPrice.HasValue)
        {
            variants = variants.Where(variant => variant.Price >= request.MinPrice.Value);
        }
        if (request.MaxPrice.HasValue)
        {
            variants = variants.Where(variant => variant.Price <= request.MaxPrice.Value);
        }

        var products = db.Products.AsNoTracking().Where(product => product.IsActive);
        // קבוצת קטגוריות: Category (ה-API הציבורי) ו/או Categories (הסוכן). בלי אף אחת - כל הקטלוג.
        var categories = (request.Categories ?? []).Append(request.Category)
            .Where(slug => !string.IsNullOrWhiteSpace(slug)).Select(slug => slug!).Distinct().ToArray();
        if (categories.Length > 0)
        {
            products = products.Where(product => categories.Contains(product.Category.Slug));
        }
        if (!string.IsNullOrWhiteSpace(request.TargetAudience))
        {
            // Women and men also see unisex products (same rule as CatalogVocabulary.AudienceIncludes).
            var includeUnisex = request.TargetAudience is "women" or "men";
            products = products.Where(product => product.TargetAudience == request.TargetAudience || (includeUnisex && product.TargetAudience == "unisex"));
        }

        return (products.Where(product => variants.Any(variant => variant.ProductId == product.Id)), variants);
    }

    public async Task<ProductCatalogDto?> GetByIdAsync(int id, CancellationToken cancellationToken)
    {
        var productRows = await db.Products.AsNoTracking()
            .Where(product => product.IsActive && product.Id == id)
            .Select(product => new ProductRow(
                product.Id,
                product.Name,
                product.Description,
                product.Category.NameHe,
                product.Category.Slug,
                product.TargetAudience,
                product.Tags,
                product.ImagePath))
            .ToListAsync(cancellationToken);
        var variants = db.ProductVariants.AsNoTracking().Where(variant => variant.IsActive && variant.StockQuantity > 0);
        return (await BuildProductsAsync(productRows, variants, cancellationToken)).SingleOrDefault();
    }

    public async Task<IReadOnlyList<CategoryDto>> GetCategoriesAsync(CancellationToken cancellationToken) =>
        await db.Categories.AsNoTracking().OrderBy(category => category.NameHe)
            .Select(category => new CategoryDto(category.Id, category.NameHe, category.Slug))
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<ColorDto>> GetColorsAsync(CancellationToken cancellationToken) =>
        await db.Colors.AsNoTracking().OrderBy(color => color.NameHe)
            .Select(color => new ColorDto(color.Id, color.NameHe, color.Slug, color.HexCode))
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyList<SizeDto>> GetSizesAsync(CancellationToken cancellationToken) =>
        await db.Sizes.AsNoTracking().OrderBy(size => size.SizeType).ThenBy(size => size.SizeSystem).ThenBy(size => size.Value)
            .Select(size => new SizeDto(size.Id, size.Value, size.SizeSystem, size.SizeType))
            .ToListAsync(cancellationToken);

    private static async Task<IReadOnlyList<ProductCatalogDto>> BuildProductsAsync(
        IReadOnlyList<ProductRow> products,
        IQueryable<ProductVariant> matchingVariants,
        CancellationToken cancellationToken)
    {
        if (products.Count == 0)
        {
            return [];
        }

        var productIds = products.Select(product => product.Id).ToArray();
        var variantRows = await matchingVariants
            .Where(variant => productIds.Contains(variant.ProductId))
            .OrderBy(variant => variant.Color.Slug)
            .ThenBy(variant => variant.Size.SizeType)
            .ThenBy(variant => variant.Size.Value)
            .Select(variant => new ProductVariantRow(
                variant.ProductId,
                new ProductVariantDto(
                    variant.Id,
                    variant.Color.NameHe,
                    variant.Color.Slug,
                    variant.Color.HexCode,
                    variant.Size.Value,
                    variant.Size.SizeSystem,
                    variant.Size.SizeType,
                    variant.SKU,
                    variant.Price,
                    variant.StockQuantity)))
            .ToListAsync(cancellationToken);

        var variantsByProduct = variantRows
            .GroupBy(row => row.ProductId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<ProductVariantDto>)group.Select(row => row.Variant).ToArray());

        return products.Select(product => new ProductCatalogDto(
            product.Id,
            product.Name,
            product.Description,
            product.CategoryNameHe,
            product.CategorySlug,
            product.TargetAudience,
            product.Tags,
            product.ImagePath,
            variantsByProduct.GetValueOrDefault(product.Id, [])))
            .ToArray();
    }

    private sealed record ProductRow(int Id, string Name, string Description, string CategoryNameHe, string CategorySlug, string TargetAudience, string[] Tags, string? ImagePath);
    private sealed record ProductVariantRow(int ProductId, ProductVariantDto Variant);
}