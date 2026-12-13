using Microsoft.AspNetCore.Mvc;
using SmartShop.Api.DTOs;
using SmartShop.Api.Services;

namespace SmartShop.Api.Controllers;

[ApiController]
[Route("api/catalog")]
public sealed class CatalogController(ICatalogService catalog) : ControllerBase
{
    [HttpGet("categories")]
    public async Task<ActionResult<IReadOnlyList<CategoryDto>>> GetCategories(CancellationToken cancellationToken) =>
        Ok(await catalog.GetCategoriesAsync(cancellationToken));

    [HttpGet("colors")]
    public async Task<ActionResult<IReadOnlyList<ColorDto>>> GetColors(CancellationToken cancellationToken) =>
        Ok(await catalog.GetColorsAsync(cancellationToken));

    [HttpGet("sizes")]
    public async Task<ActionResult<IReadOnlyList<SizeDto>>> GetSizes(CancellationToken cancellationToken) =>
        Ok(await catalog.GetSizesAsync(cancellationToken));
}