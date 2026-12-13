using SmartShop.Api.DTOs;

namespace SmartShop.Api.Services;

public interface ICatalogService
{
    Task<IReadOnlyList<ProductCatalogDto>> SearchAsync(CatalogSearchRequest request, CancellationToken cancellationToken);
    Task<ProductCatalogDto?> GetByIdAsync(int id, CancellationToken cancellationToken);
    Task<IReadOnlyList<CategoryDto>> GetCategoriesAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<ColorDto>> GetColorsAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<SizeDto>> GetSizesAsync(CancellationToken cancellationToken);
}