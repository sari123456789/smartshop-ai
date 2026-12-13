using Microsoft.AspNetCore.Mvc;
using SmartShop.Api.DTOs;
using SmartShop.Api.Services;

namespace SmartShop.Api.Controllers;

[ApiController]
[Route("api/products")]
public sealed class ProductsController(ICatalogService catalog) : ControllerBase
{
    [HttpGet("search")]
    [ProducesResponseType<IReadOnlyList<ProductCatalogDto>>(StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<ProductCatalogDto>>> Search([FromQuery] CatalogSearchRequest request, CancellationToken cancellationToken) =>
        Ok(await catalog.SearchAsync(request, cancellationToken));

    [HttpGet("{id:int}")]
    [ProducesResponseType<ProductCatalogDto>(StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ProductCatalogDto>> GetById(int id, CancellationToken cancellationToken)
    {
        if (id < 1)
        {
            return BadRequest();
        }

        var product = await catalog.GetByIdAsync(id, cancellationToken);
        return product is null ? NotFound() : Ok(product);
    }
}