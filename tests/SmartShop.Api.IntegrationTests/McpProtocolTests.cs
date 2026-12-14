using System.Text.Json;
using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SmartShop.Api.Agent;
using SmartShop.Api.Data;
using SmartShop.Api.Mcp;
using SmartShop.Api.Models;
using Xunit;

namespace SmartShop.Api.IntegrationTests;

/// <summary>
/// Phase 4: the tools are bound to a server-issued AgentRun passed in a transport header.
/// Every test creates an authorized run deliberately instead of calling the tools anonymously.
/// </summary>
public sealed class McpProtocolTests(CatalogDatabaseFixture fixture) : IClassFixture<CatalogDatabaseFixture>
{
    private static readonly SearchFilters WhiteShoes38 = new()
    {
        Category = "shoes", Color = "white", Size = "38", SizeType = "footwear", SizeSystem = "EU",
        TargetAudience = "women", MinPrice = 200, MaxPrice = 300
    };

    [Fact]
    public async Task DiscoversOnlyTheFourExplicitCatalogTools()
    {
        await using var connection = await ConnectAsync();

        var tools = await connection.Client.ListToolsAsync();

        Assert.Equal(
            ["check_availability", "find_alternatives", "get_product_details", "search_products"],
            tools.Select(tool => tool.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task McpEndpointIsNotMappedOutsideDevelopmentUnlessEnabled()
    {
        // Phase 7A: production now requires a valid configuration; MCP stays off unless Mcp:Enabled=true.
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:SmartShop", fixture.ConnectionString);
            foreach (var (key, value) in ProductionReadinessTests.ValidProductionSettings)
            {
                builder.UseSetting(key, value);
            }
        });
        using var httpClient = factory.CreateClient();

        using var response = await httpClient.GetAsync("/mcp");
        using var devRuns = await httpClient.PostAsync("/internal/dev/agent-runs", null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, devRuns.StatusCode);
    }

    [Fact]
    public async Task AdvertisesSessionAwareInputSchemas()
    {
        await using var connection = await ConnectAsync();

        var tools = await connection.Client.ListToolsAsync();
        var searchProperties = Properties(tools, "search_products");
        var detailSchema = Assert.Single(tools, tool => tool.Name == "get_product_details").ProtocolTool.InputSchema;
        var alternativeProperties = Properties(tools, "find_alternatives");

        Assert.Equal(["changes", "intent", "intentEvidence", "limit"], searchProperties.Order());
        Assert.Contains("position", detailSchema.GetProperty("required").EnumerateArray().Select(value => value.GetString()));
        Assert.DoesNotContain("variantId", detailSchema.GetProperty("properties").EnumerateObject().Select(property => property.Name));
        // The model can neither pass replacement filters nor choose a run.
        Assert.Equal(["relaxationType"], alternativeProperties);
        Assert.DoesNotContain(tools.SelectMany(tool => tool.ProtocolTool.InputSchema.GetProperty("properties").EnumerateObject()),
            property => property.Name.Contains("run", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task CallsWithoutAValidRunAreRejected()
    {
        await using var missing = await ConnectAsync(runId: null);
        await using var unknown = await ConnectAsync(runId: Guid.NewGuid());
        var expiredRunId = await CreateRunAsync(new WorkingState { Filters = WhiteShoes38 }, expired: true);
        await using var expired = await ConnectAsync(runId: expiredRunId);

        foreach (var connection in new[] { missing, unknown, expired })
        {
            var result = await connection.Client.CallToolAsync("search_products", new Dictionary<string, object?>());
            Assert.True(result.IsError);
        }
    }

    [Fact]
    public async Task SearchReturnsOnlyVariantsMatchingAllApprovedFilters()
    {
        await using var connection = await ConnectAsync(new WorkingState { Filters = WhiteShoes38 });

        var search = GetStructuredContent(await connection.Client.CallToolAsync("search_products", new Dictionary<string, object?>()));
        var results = search.GetProperty("results").EnumerateArray().ToArray();

        Assert.Equal("ok", search.GetProperty("status").GetString());
        Assert.NotEmpty(results);
        foreach (var product in results)
        {
            Assert.Equal("shoes", product.GetProperty("categorySlug").GetString());
            Assert.Contains(product.GetProperty("targetAudience").GetString(), new[] { "women", "unisex" });
            var variants = product.GetProperty("variants").EnumerateArray().ToArray();
            Assert.NotEmpty(variants);
            foreach (var variant in variants)
            {
                Assert.Equal("white", variant.GetProperty("colorSlug").GetString());
                Assert.Equal("38", variant.GetProperty("size").GetString());
                Assert.Equal("footwear", variant.GetProperty("sizeType").GetString());
                Assert.InRange(variant.GetProperty("price").GetDecimal(), 200m, 300m);
                Assert.True(variant.GetProperty("stockQuantity").GetInt32() > 0);
            }
        }
    }

    [Fact]
    public async Task SearchAppliesEvidencedChangesAndRecordsAReceipt()
    {
        var runId = await CreateRunAsync(new WorkingState { Filters = WhiteShoes38 }, message: "ובשחור?");
        await using var connection = await ConnectAsync(runId: runId);

        var search = GetStructuredContent(await connection.Client.CallToolAsync("search_products", new Dictionary<string, object?>
        {
            ["changes"] = new[] { new Dictionary<string, object?> { ["field"] = "color", ["op"] = "set", ["value"] = "black", ["evidence"] = "בשחור" } }
        }));
        var run = await LoadRunAsync(runId);
        var receipt = Assert.Single(AgentJson.Deserialize<List<ToolReceipt>>(run.ToolReceiptsJson));
        var state = AgentJson.Deserialize<WorkingState>(run.WorkingStateJson);

        Assert.Equal("black", search.GetProperty("appliedFilters").GetProperty("color").GetString());
        Assert.Equal(300m, search.GetProperty("appliedFilters").GetProperty("maxPrice").GetDecimal());
        Assert.Equal(WhiteShoes38 with { Color = "black" }, state.Filters);
        Assert.Equal(1, receipt.FilterVersion);
        Assert.Equal(search.GetProperty("results").EnumerateArray()
            .SelectMany(item => item.GetProperty("variants").EnumerateArray()).Select(variant => variant.GetProperty("variantId").GetInt32()), receipt.VariantIds);
    }

    [Fact]
    public async Task UnsupportedChangesAreRejectedWithoutChangingState()
    {
        var runId = await CreateRunAsync(new WorkingState { Filters = WhiteShoes38 }, message: "משהו אחר");
        await using var connection = await ConnectAsync(runId: runId);

        var search = GetStructuredContent(await connection.Client.CallToolAsync("search_products", new Dictionary<string, object?>
        {
            ["changes"] = new[] { new Dictionary<string, object?> { ["field"] = "maxPrice", ["op"] = "clear", ["evidence"] = "בלי תקציב" } }
        }));

        Assert.Equal("rejected", search.GetProperty("status").GetString());
        Assert.Equal(WhiteShoes38, AgentJson.Deserialize<WorkingState>((await LoadRunAsync(runId)).WorkingStateJson).Filters);
    }

    [Fact]
    public async Task InvalidToolArgumentsAreReturnedAsInvalidParams()
    {
        await using var connection = await ConnectAsync(new WorkingState { Filters = WhiteShoes38 });

        var exception = await Assert.ThrowsAsync<McpProtocolException>(() => connection.Client.CallToolAsync(
            "search_products",
            new Dictionary<string, object?> { ["limit"] = 101 }).AsTask());

        Assert.Equal(McpErrorCode.InvalidParams, exception.ErrorCode);
    }

    [Fact]
    public async Task DetailsResolveOnlyTheVariantAtTheTrustedPosition()
    {
        var variantId = await FindVariantIdAsync("Classic Comfort", "white", "38");
        await using var connection = await ConnectAsync(WithPositions(variantId));

        var details = GetStructuredContent(await connection.Client.CallToolAsync("get_product_details", new Dictionary<string, object?> { ["position"] = 1 }));

        Assert.Equal("found", details.GetProperty("status").GetString());
        Assert.Equal(variantId, details.GetProperty("variant").GetProperty("id").GetInt32());
        Assert.Equal(1, details.GetProperty("product").GetProperty("variants").GetArrayLength());
    }

    [Fact]
    public async Task UnknownPositionIsReportedExplicitly()
    {
        await using var connection = await ConnectAsync(WithPositions());

        var details = GetStructuredContent(await connection.Client.CallToolAsync("get_product_details", new Dictionary<string, object?> { ["position"] = 3 }));

        Assert.Equal("unknown_position", details.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, details.GetProperty("variant").ValueKind);
    }

    [Fact]
    public async Task AvailabilityReportsOutOfStockState()
    {
        var variantId = await FindVariantIdAsync("Classic Comfort", "white", "39");
        await using var connection = await ConnectAsync(WithPositions(variantId));

        var availability = GetStructuredContent(await connection.Client.CallToolAsync("check_availability", new Dictionary<string, object?> { ["position"] = 1 }));

        Assert.Equal("out_of_stock", availability.GetProperty("status").GetString());
        Assert.Equal(0, availability.GetProperty("stockQuantity").GetInt32());
        Assert.Equal(249m, availability.GetProperty("price").GetDecimal());
    }

    [Fact]
    public async Task DetailsAndAvailabilityReportInactiveEntitiesExplicitly()
    {
        var inactiveVariantId = await FindVariantIdBySkuAsync("SS-002-black-38");
        var inactiveProductVariantId = await FindVariantIdForProductAsync("Waypoint Tote", "One Size");
        await using var connection = await ConnectAsync(WithPositions(inactiveVariantId, inactiveProductVariantId));

        var inactiveVariant = GetStructuredContent(await connection.Client.CallToolAsync("get_product_details", new Dictionary<string, object?> { ["position"] = 1 }));
        var inactiveProduct = GetStructuredContent(await connection.Client.CallToolAsync("check_availability", new Dictionary<string, object?> { ["position"] = 2 }));

        Assert.Equal("inactive_variant", inactiveVariant.GetProperty("status").GetString());
        Assert.Equal("inactive_product", inactiveProduct.GetProperty("status").GetString());
    }

    [Fact]
    public async Task PriceRelaxationIsBoundedToTenPercent()
    {
        var filters = new SearchFilters { Category = "shoes", TargetAudience = "women", MaxPrice = 249 };
        var runId = await CreateRunAsync(new WorkingState { Filters = filters });
        await using var connection = await ConnectAsync(runId: runId);

        var response = GetStructuredContent(await CallAlternativesAsync(connection.Client, "price"));
        var alternatives = response.GetProperty("alternatives").EnumerateArray().ToArray();

        Assert.Equal(273.9m, response.GetProperty("appliedConstraint").GetProperty("maxPrice").GetDecimal());
        Assert.NotEmpty(alternatives);
        foreach (var alternative in alternatives)
        {
            var difference = alternative.GetProperty("difference");
            Assert.Equal("price", difference.GetProperty("type").GetString());
            Assert.InRange(difference.GetProperty("percentOverMaximum").GetDecimal(), 0m, 10m);
            Assert.InRange(alternative.GetProperty("variant").GetProperty("price").GetDecimal(), 249.01m, 273.9m);
        }
        // Approved filters are never relaxed automatically.
        Assert.Equal(filters, AgentJson.Deserialize<WorkingState>((await LoadRunAsync(runId)).WorkingStateJson).Filters);
    }

    [Fact]
    public async Task AlternativesPreserveMandatoryFilters()
    {
        await using var connection = await ConnectAsync(new WorkingState { Filters = WhiteShoes38 with { Color = null, MinPrice = 150, MaxPrice = 249 } });

        var alternatives = GetStructuredContent(await CallAlternativesAsync(connection.Client, "price")).GetProperty("alternatives").EnumerateArray().ToArray();

        Assert.NotEmpty(alternatives);
        foreach (var variant in alternatives.Select(item => item.GetProperty("variant")))
        {
            Assert.Equal("shoes", variant.GetProperty("categorySlug").GetString());
            Assert.Equal("women", variant.GetProperty("targetAudience").GetString());
            Assert.Equal("38", variant.GetProperty("size").GetString());
            Assert.Equal("footwear", variant.GetProperty("sizeType").GetString());
            Assert.InRange(variant.GetProperty("price").GetDecimal(), 150m, 273.9m);
        }
    }

    [Fact]
    public async Task ColorRelaxationChangesOnlyColor()
    {
        await using var connection = await ConnectAsync(new WorkingState { Filters = WhiteShoes38 with { MinPrice = null } });

        var response = GetStructuredContent(await CallAlternativesAsync(connection.Client, "color"));
        var alternatives = response.GetProperty("alternatives").EnumerateArray().ToArray();

        Assert.Equal(JsonValueKind.Null, response.GetProperty("appliedConstraint").GetProperty("color").ValueKind);
        Assert.NotEmpty(alternatives);
        foreach (var alternative in alternatives)
        {
            var variant = alternative.GetProperty("variant");
            Assert.Equal("color", alternative.GetProperty("difference").GetProperty("type").GetString());
            Assert.NotEqual("white", variant.GetProperty("colorSlug").GetString());
            Assert.Equal("38", variant.GetProperty("size").GetString());
            Assert.Equal("women", variant.GetProperty("targetAudience").GetString());
            Assert.True(variant.GetProperty("price").GetDecimal() <= 300m);
        }
    }

    [Fact]
    public async Task ToolCallsDoNotMutateCatalogState()
    {
        var variantId = await FindVariantIdAsync("Classic Comfort", "white", "38");
        await using var db = new SmartShopDbContext(fixture.Options);
        var before = await SnapshotAsync(db);
        await using var connection = await ConnectAsync(WithPositions(variantId));

        await connection.Client.CallToolAsync("get_product_details", new Dictionary<string, object?> { ["position"] = 1 });
        await connection.Client.CallToolAsync("check_availability", new Dictionary<string, object?> { ["position"] = 1 });

        Assert.Equal(before, await SnapshotAsync(db));
    }

    [Fact]
    public async Task InvalidAlternativeRelaxationIsRejected()
    {
        await using var connection = await ConnectAsync(new WorkingState { Filters = WhiteShoes38 });

        var exception = await Assert.ThrowsAsync<McpProtocolException>(() => CallAlternativesAsync(connection.Client, "both"));

        Assert.Equal(McpErrorCode.InvalidParams, exception.ErrorCode);
    }

    [Fact]
    public async Task PriceRelaxationRequiresApprovedMaximumPrice()
    {
        await using var connection = await ConnectAsync(new WorkingState { Filters = new SearchFilters { Category = "shoes" } });

        var exception = await Assert.ThrowsAsync<McpProtocolException>(() => CallAlternativesAsync(connection.Client, "price"));

        Assert.Equal(McpErrorCode.InvalidParams, exception.ErrorCode);
    }

    [Fact]
    public async Task ColorRelaxationRequiresApprovedColor()
    {
        await using var connection = await ConnectAsync(new WorkingState { Filters = new SearchFilters { Category = "shoes" } });

        var exception = await Assert.ThrowsAsync<McpProtocolException>(() => CallAlternativesAsync(connection.Client, "color"));

        Assert.Equal(McpErrorCode.InvalidParams, exception.ErrorCode);
    }

    private static WorkingState WithPositions(params int[] variantIds) => new()
    {
        PreviousResults = variantIds.Select((id, index) => new ResultReference(index + 1, id, 0, ResultKind.Exact)).ToList()
    };

    private Task<McpTestConnection> ConnectAsync(WorkingState? state = null) =>
        ConnectWithStateAsync(state ?? new WorkingState());

    private async Task<McpTestConnection> ConnectWithStateAsync(WorkingState state) =>
        await ConnectAsync(runId: await CreateRunAsync(state));

    private async Task<McpTestConnection> ConnectAsync(Guid? runId)
    {
        var factory = CreateFactory();
        var httpClient = factory.CreateClient();
        if (runId.HasValue)
        {
            httpClient.DefaultRequestHeaders.Add(SmartShopMcpTools.RunIdHeader, runId.Value.ToString());
        }
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }, httpClient);
        var client = await McpClient.CreateAsync(transport, loggerFactory: NullLoggerFactory.Instance);
        return new McpTestConnection(factory, httpClient, client);
    }

    private WebApplicationFactory<Program> CreateFactory() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:SmartShop", fixture.ConnectionString);
        });

    private async Task<Guid> CreateRunAsync(WorkingState state, string message = "test", bool expired = false)
    {
        await using var db = new SmartShopDbContext(fixture.Options);
        var session = new ChatSession { Id = Guid.NewGuid(), OwnerTokenHash = new string('0', 64), ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
        db.ChatSessions.Add(session);
        await db.SaveChangesAsync();
        var run = await new AgentRunStore(db, TimeProvider.System).CreateAsync(session.Id, 0, message, state, CancellationToken.None);
        if (expired)
        {
            await db.AgentRuns.Where(item => item.RunId == run.RunId)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
        }
        return run.RunId;
    }

    private async Task<AgentRun> LoadRunAsync(Guid runId)
    {
        await using var db = new SmartShopDbContext(fixture.Options);
        return await db.AgentRuns.AsNoTracking().SingleAsync(run => run.RunId == runId);
    }

    private static string[] Properties(IList<McpClientTool> tools, string name) =>
        Assert.Single(tools, tool => tool.Name == name).ProtocolTool.InputSchema.GetProperty("properties")
            .EnumerateObject().Select(property => property.Name).ToArray();

    private async Task<int> FindVariantIdAsync(string productName, string colorSlug, string size)
    {
        await using var db = new SmartShopDbContext(fixture.Options);
        return await db.ProductVariants.AsNoTracking()
            .Where(variant => variant.Product.Name == productName && variant.Color.Slug == colorSlug && variant.Size.Value == size)
            .Select(variant => variant.Id)
            .SingleAsync();
    }

    private async Task<int> FindVariantIdBySkuAsync(string sku)
    {
        await using var db = new SmartShopDbContext(fixture.Options);
        return await db.ProductVariants.AsNoTracking().Where(variant => variant.SKU == sku)
            .Select(variant => variant.Id).SingleAsync();
    }

    private async Task<int> FindVariantIdForProductAsync(string productName, string size)
    {
        await using var db = new SmartShopDbContext(fixture.Options);
        return await db.ProductVariants.AsNoTracking()
            .Where(variant => variant.Product.Name == productName && variant.Size.Value == size)
            .OrderBy(variant => variant.Id)
            .Select(variant => variant.Id)
            .FirstAsync();
    }

    private static async Task<CallToolResult> CallAlternativesAsync(McpClient client, string relaxationType) =>
        await client.CallToolAsync("find_alternatives", new Dictionary<string, object?> { ["relaxationType"] = relaxationType });

    private static JsonElement GetStructuredContent(CallToolResult result)
    {
        Assert.NotEqual(true, result.IsError);
        Assert.True(result.StructuredContent.HasValue);
        return result.StructuredContent.Value;
    }

    private static async Task<string> SnapshotAsync(SmartShopDbContext db)
    {
        var categories = await db.Categories.AsNoTracking().OrderBy(item => item.Id)
            .Select(item => new { item.Id, item.NameHe, item.Slug }).ToArrayAsync();
        var colors = await db.Colors.AsNoTracking().OrderBy(item => item.Id)
            .Select(item => new { item.Id, item.NameHe, item.Slug, item.HexCode }).ToArrayAsync();
        var sizes = await db.Sizes.AsNoTracking().OrderBy(item => item.Id)
            .Select(item => new { item.Id, item.Value, item.SizeSystem, item.SizeType }).ToArrayAsync();
        var products = await db.Products.AsNoTracking().OrderBy(item => item.Id)
            .Select(item => new { item.Id, item.Name, item.Description, item.CategoryId, item.TargetAudience, item.Tags, item.ImagePath, item.IsActive }).ToArrayAsync();
        var variants = await db.ProductVariants.AsNoTracking()
            .OrderBy(variant => variant.Id)
            .Select(variant => new VariantSnapshot(variant.Id, variant.StockQuantity, variant.Price, variant.IsActive))
            .ToArrayAsync();
        return JsonSerializer.Serialize(new { categories, colors, sizes, products, variants });
    }

    private sealed record VariantSnapshot(int Id, int StockQuantity, decimal Price, bool IsActive);

    private sealed class McpTestConnection(WebApplicationFactory<Program> factory, HttpClient httpClient, McpClient client) : IAsyncDisposable
    {
        public McpClient Client { get; } = client;

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            httpClient.Dispose();
            await factory.DisposeAsync();
        }
    }
}
