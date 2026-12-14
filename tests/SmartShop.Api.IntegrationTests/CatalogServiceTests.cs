using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations;
using SmartShop.Api.Data;
using SmartShop.Api.DTOs;
using SmartShop.Api.Services;
using Testcontainers.PostgreSql;
using Xunit;

namespace SmartShop.Api.IntegrationTests;

public sealed class CatalogDatabaseFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder()
        .WithImage("postgres:17-alpine")
        .WithDatabase("smartshop_tests")
        .WithUsername("smartshop")
        .WithPassword("test-only-password")
        .Build();
    public DbContextOptions<SmartShopDbContext> Options { get; private set; } = null!;
    public string ConnectionString => _postgres.GetConnectionString();

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        Options = new DbContextOptionsBuilder<SmartShopDbContext>()
            .UseNpgsql(_postgres.GetConnectionString())
            .Options;

        await using var db = new SmartShopDbContext(Options);
        await db.Database.MigrateAsync();
        await DbSeeder.SeedAsync(db);
    }

    public Task DisposeAsync() => _postgres.DisposeAsync().AsTask();
}

public sealed class CatalogServiceTests(CatalogDatabaseFixture fixture) : IClassFixture<CatalogDatabaseFixture>
{
    private readonly DbContextOptions<SmartShopDbContext> _options = fixture.Options;

    [Fact]
    public async Task ExactColorAndSizeCombinationReturnsOnlyMatchingVariant()
    {
        await using var db = new SmartShopDbContext(_options);
        var service = new CatalogService(db);

        var result = await service.SearchAsync(new CatalogSearchRequest
        {
            Category = "shoes",
            Color = "white",
            Size = "38",
            SizeType = "footwear"
        }, CancellationToken.None);

        var classicComfort = Assert.Single(result, product => product.Name == "Classic Comfort");
        var variant = Assert.Single(classicComfort.Variants);
        Assert.Equal("white", variant.ColorSlug);
        Assert.Equal("38", variant.Size);
        Assert.Equal(249m, variant.Price);
    }

    [Fact]
    public async Task OffsetPagesThroughTheWholeCatalogWithoutDuplicates()
    {
        // עמוד הקטלוג: עמודים של 12 לפי סדר קבוע, עד שהעמוד חוזר קצר - בלי כפילויות ובלי לדלג על מוצר.
        await using var db = new SmartShopDbContext(fixture.Options);
        var service = new CatalogService(db);
        var all = await service.SearchAsync(new CatalogSearchRequest { Limit = 100 }, default);
        var paged = new List<int>();
        for (var offset = 0; ; offset += 12)
        {
            var page = await service.SearchAsync(new CatalogSearchRequest { Limit = 12, Offset = offset }, default);
            paged.AddRange(page.Select(product => product.Id));
            if (page.Count < 12)
            {
                break;
            }
        }
        Assert.Equal(all.Select(product => product.Id), paged);
        var negative = new CatalogSearchRequest { Offset = -1 };
        Assert.Throws<ValidationException>(() => Validator.ValidateObject(negative, new ValidationContext(negative), true));
    }

    [Fact]
    public async Task MaximumPriceFiltersVariants()
    {
        await using var db = new SmartShopDbContext(_options);
        var service = new CatalogService(db);

        var result = await service.SearchAsync(new CatalogSearchRequest { MaxPrice = 120m }, CancellationToken.None);

        Assert.NotEmpty(result);
        Assert.All(result.SelectMany(product => product.Variants), variant => Assert.True(variant.Price <= 120m));
    }

    [Fact]
    public async Task OutOfStockVariantsAreExcluded()
    {
        await using var db = new SmartShopDbContext(_options);
        var service = new CatalogService(db);

        var result = await service.SearchAsync(new CatalogSearchRequest
        {
            Category = "shoes",
            Color = "white",
            Size = "39",
            SizeType = "footwear"
        }, CancellationToken.None);

        Assert.DoesNotContain(result, product => product.Name == "Classic Comfort");
        Assert.All(result.SelectMany(product => product.Variants), variant => Assert.True(variant.StockQuantity > 0));
    }

    [Fact]
    public async Task InactiveProductsAreExcluded()
    {
        await using var db = new SmartShopDbContext(_options);
        var service = new CatalogService(db);

        var result = await service.SearchAsync(new CatalogSearchRequest { Category = "bags" }, CancellationToken.None);

        Assert.DoesNotContain(result, product => product.Name == "Waypoint Tote");
    }

    [Fact]
    public async Task InactiveVariantsAreExcluded()
    {
        await using var db = new SmartShopDbContext(_options);
        var service = new CatalogService(db);

        var result = await service.SearchAsync(new CatalogSearchRequest
        {
            Category = "shoes",
            Color = "black",
            Size = "38",
            SizeType = "footwear"
        }, CancellationToken.None);

        Assert.DoesNotContain(result.SelectMany(product => product.Variants), variant => variant.SKU == "SS-002-black-38");
    }

    [Fact]
    public async Task UnknownFilterReturnsEmptyResult()
    {
        await using var db = new SmartShopDbContext(_options);
        var service = new CatalogService(db);

        var result = await service.SearchAsync(new CatalogSearchRequest { Category = "unknown-category" }, CancellationToken.None);

        Assert.Empty(result);
    }

    [Fact]
    public async Task InvalidPriceRangeIsRejected()
    {
        await using var db = new SmartShopDbContext(_options);
        var service = new CatalogService(db);

        await Assert.ThrowsAsync<ValidationException>(() => service.SearchAsync(
            new CatalogSearchRequest { MinPrice = 300m, MaxPrice = 200m }, CancellationToken.None));
    }

    [Fact]
    public async Task CrossVariantMatchesDoNotSatisfyCombinedFilters()
    {
        await using var db = new SmartShopDbContext(_options);
        var service = new CatalogService(db);

        var northlineVariants = await db.ProductVariants.AsNoTracking()
            .Where(variant => variant.Product.Name == "Northline Runner" && variant.IsActive && variant.StockQuantity > 0)
            .Select(variant => new { variant.Color.Slug, variant.Price })
            .ToListAsync();
        Assert.Contains(northlineVariants, variant => variant.Slug == "blue");
        Assert.Contains(northlineVariants, variant => variant.Slug != "blue" && variant.Price <= 329m);
        Assert.DoesNotContain(northlineVariants, variant => variant.Slug == "blue" && variant.Price <= 329m);

        var result = await service.SearchAsync(new CatalogSearchRequest
        {
            Category = "shoes",
            TargetAudience = "unisex",
            Color = "blue",
            MaxPrice = 329m
        }, CancellationToken.None);

        Assert.DoesNotContain(result, product => product.Name == "Northline Runner");
        Assert.All(result.SelectMany(product => product.Variants), variant =>
        {
            Assert.Equal("blue", variant.ColorSlug);
            Assert.True(variant.Price <= 329m);
        });
    }

    [Fact]
    public async Task NegativeMinimumPriceIsRejectedWhenCalledDirectly()
    {
        await using var db = new SmartShopDbContext(_options);
        var service = new CatalogService(db);

        await Assert.ThrowsAsync<ValidationException>(() => service.SearchAsync(
            new CatalogSearchRequest { MinPrice = -1m }, CancellationToken.None));
    }

    [Fact]
    public async Task NegativeMaximumPriceIsRejectedWhenCalledDirectly()
    {
        await using var db = new SmartShopDbContext(_options);
        var service = new CatalogService(db);

        await Assert.ThrowsAsync<ValidationException>(() => service.SearchAsync(
            new CatalogSearchRequest { MaxPrice = -1m }, CancellationToken.None));
    }

    [Fact]
    public async Task MinimumPriceFiltersVariants()
    {
        await using var db = new SmartShopDbContext(_options);
        var service = new CatalogService(db);

        var result = await service.SearchAsync(new CatalogSearchRequest { MinPrice = 300m }, CancellationToken.None);

        Assert.NotEmpty(result);
        Assert.All(result.SelectMany(product => product.Variants), variant => Assert.True(variant.Price >= 300m));
    }

    [Fact]
    public async Task TargetAudienceFiltersProductsAndIncludesUnisex()
    {
        await using var db = new SmartShopDbContext(_options);
        var service = new CatalogService(db);

        var women = await service.SearchAsync(new CatalogSearchRequest { TargetAudience = "women" }, CancellationToken.None);
        var unisex = await service.SearchAsync(new CatalogSearchRequest { TargetAudience = "unisex" }, CancellationToken.None);

        Assert.All(women, product => Assert.Contains(product.TargetAudience, new[] { "women", "unisex" }));
        Assert.Contains(women, product => product.TargetAudience == "women");
        Assert.Contains(women, product => product.TargetAudience == "unisex");
        // An explicit "unisex" request does not widen to gendered products.
        Assert.All(unisex, product => Assert.Equal("unisex", product.TargetAudience));
    }

    [Fact]
    public async Task SizeSystemFiltersVariants()
    {
        await using var db = new SmartShopDbContext(_options);
        var service = new CatalogService(db);

        var result = await service.SearchAsync(new CatalogSearchRequest
        {
            Category = "shoes",
            Size = "38",
            SizeType = "footwear",
            SizeSystem = "EU"
        }, CancellationToken.None);

        Assert.NotEmpty(result);
        Assert.All(result.SelectMany(product => product.Variants), variant => Assert.Equal("EU", variant.SizeSystem));
    }

    [Fact]
    public async Task InvalidLimitIsRejectedWhenCalledDirectly()
    {
        await using var db = new SmartShopDbContext(_options);
        var service = new CatalogService(db);

        await Assert.ThrowsAsync<ValidationException>(() => service.SearchAsync(
            new CatalogSearchRequest { Limit = 101 }, CancellationToken.None));
    }

    [Fact]
    public async Task ReturnedVariantIdsAreUnique()
    {
        await using var db = new SmartShopDbContext(_options);
        var service = new CatalogService(db);

        var result = await service.SearchAsync(new CatalogSearchRequest(), CancellationToken.None);
        var variantIds = result.SelectMany(product => product.Variants).Select(variant => variant.Id).ToArray();

        Assert.Equal(variantIds.Length, variantIds.Distinct().Count());
    }
}