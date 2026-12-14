using SmartShop.Api.DTOs;

namespace SmartShop.Api.Services;

public interface ICatalogService
{
    Task<IReadOnlyList<ProductCatalogDto>> SearchAsync(CatalogSearchRequest request, CancellationToken cancellationToken);
    // מספר המוצרים התואמים למסננים הקשיחים - ספירה אמיתית ב-SQL, בלי תקרת Limit (לתצוגה "הוצגו X מתוך Y").
    Task<int> CountAsync(CatalogSearchRequest request, CancellationToken cancellationToken);
    Task<ProductCatalogDto?> GetByIdAsync(int id, CancellationToken cancellationToken);
    Task<IReadOnlyList<CategoryDto>> GetCategoriesAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<ColorDto>> GetColorsAsync(CancellationToken cancellationToken);
    Task<IReadOnlyList<SizeDto>> GetSizesAsync(CancellationToken cancellationToken);
}