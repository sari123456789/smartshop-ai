using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SmartShop.Api.Agent;
using SmartShop.Api.Chat;
using SmartShop.Api.Data;
using SmartShop.Api.Models;
using SmartShop.Api.Semantic;
using SmartShop.Api.Services;
using Xunit;

namespace SmartShop.Api.IntegrationTests;

/// <summary>
/// Retrieval pipeline tests with the deterministic lexical mock provider. They verify ordering of
/// hard filtering vs ranking, provenance and failure handling, NOT semantic retrieval quality.
/// </summary>
public sealed class SemanticSearchTests(CatalogDatabaseFixture fixture) : IClassFixture<CatalogDatabaseFixture>, IAsyncLifetime
{
    private const string WalkingMessage = "נעליים נוחות להליכה";
    private static readonly FilterChange WalkingPreference = new() { Field = "preference.feature", Op = "set", Value = "נעלי הליכה נוחות", Evidence = "נוחות להליכה" };
    private readonly MockEmbeddingProvider _mock = new();

    // Every test starts from a complete, current mock index (also repairs mutations of earlier tests).
    public async Task InitializeAsync()
    {
        await using var db = Db();
        await new ProductEmbeddingIndexer(db, _mock, TimeProvider.System).IndexAsync(default);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task RankingHappensBeforeTheFinalTopK()
    {
        var shoes = new SearchFilters { Category = "shoes" };

        var unranked = await SearchAsync(shoes, null, limit: 1);
        var ranked = await SearchAsync(shoes, WalkingPreference, limit: 1);

        Assert.Equal("none", unranked.Ranking);
        Assert.Equal("Atlas Trail", Assert.Single(unranked.Results).Name); // alphabetical first
        Assert.Equal("semantic", ranked.Ranking);
        Assert.Equal("Classic Comfort", Assert.Single(ranked.Results).Name);
        Assert.True(ranked.CandidateCount > 1);
    }

    [Fact]
    public async Task HardFiltersAlwaysWinOverSimilarity()
    {
        // Classic Comfort is the strongest lexical match but costs more than 240.
        var result = await SearchAsync(new SearchFilters { Category = "shoes", MaxPrice = 240 }, WalkingPreference);

        Assert.NotEmpty(result.Results);
        Assert.DoesNotContain(result.Results, item => item.Name == "Classic Comfort");
        Assert.All(result.Results.SelectMany(item => item.Variants), variant => Assert.True(variant.Price <= 240));
        Assert.All(result.Results, item => Assert.Equal("shoes", item.CategorySlug));
    }

    [Fact]
    public async Task WrongSizeAndOutOfStockVariantsAreExcluded()
    {
        // Classic Comfort white 39 exists but has zero stock.
        var result = await SearchAsync(new SearchFilters { Category = "shoes", Color = "white", Size = "39" }, WalkingPreference);

        Assert.DoesNotContain(result.Results, item => item.Name == "Classic Comfort");
        Assert.All(result.Results.SelectMany(item => item.Variants), variant =>
        {
            Assert.Equal("39", variant.Size);
            Assert.Equal("white", variant.ColorSlug);
            Assert.True(variant.StockQuantity > 0);
        });
    }

    [Fact]
    public async Task RankingIsDeterministicAndReturnsRetrievedCatalogText()
    {
        var first = await SearchAsync(new SearchFilters { Category = "shoes" }, WalkingPreference);
        var second = await SearchAsync(new SearchFilters { Category = "shoes" }, WalkingPreference);

        Assert.Equal(first.Results.Select(item => (item.ProductId, item.RelevanceScore)), second.Results.Select(item => (item.ProductId, item.RelevanceScore)));
        var scores = first.Results.Select(item => item.RelevanceScore!.Value).ToArray();
        Assert.Equal(scores.OrderByDescending(score => score), scores);
        Assert.All(first.Results, item => Assert.False(string.IsNullOrWhiteSpace(item.Description)));
    }

    [Fact]
    public async Task MissingModelMismatchedAndWrongDimensionEmbeddingsAreReportedNotCompared()
    {
        var ids = await ProductIdsAsync("Classic Comfort", "Pebble Sandal", "Luma Ballet");
        await using (var db = Db())
        {
            await db.ProductEmbeddings.Where(item => item.ProductId == ids[0]).ExecuteDeleteAsync();
            await db.ProductEmbeddings.Where(item => item.ProductId == ids[1]).ExecuteUpdateAsync(setters => setters.SetProperty(item => item.ModelId, "other-model"));
            await db.ProductEmbeddings.Where(item => item.ProductId == ids[2])
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Embedding, new float[] { 1, 0, 0 }).SetProperty(item => item.Dimensions, 3));
        }

        var result = await SearchAsync(new SearchFilters { Category = "shoes" }, WalkingPreference);

        Assert.Equal("semantic_partial_missing_embeddings", result.Ranking);
        Assert.Equal(ids.Order(), result.MissingEmbeddingProductIds!.Order());
        // Unranked products are still hard-filter matches, listed after all ranked ones without a score.
        await using (var db = Db())
        {
            var candidates = await new CatalogService(db).SearchAsync(new SearchFilters { Category = "shoes" }.ToSearchRequest(100), default);
            var ranking = await new SemanticRanker(db, _mock).RankAsync(candidates, new Dictionary<string, string> { ["feature"] = "נעלי הליכה" }, default);
            Assert.Equal(candidates.Count, ranking.Products.Count);
            Assert.Equal(ids.Order(), ranking.Products.TakeLast(3).Select(item => item.Product.Id).Order());
            Assert.All(ranking.Products.TakeLast(3), item => Assert.Null(item.Score));
            Assert.All(ranking.Products.SkipLast(3), item => Assert.NotNull(item.Score));
        }

        await using var repair = Db();
        var report = await new ProductEmbeddingIndexer(repair, _mock, TimeProvider.System).IndexAsync(default);
        Assert.Equal(3, report.Embedded);
    }

    [Fact]
    public async Task IndexingIsIdempotentAndIgnoresPriceAndStock()
    {
        var id = (await ProductIdsAsync("Atlas Trail"))[0];
        await using var db = Db();
        var indexer = new ProductEmbeddingIndexer(db, _mock, TimeProvider.System);

        Assert.Equal(0, (await indexer.IndexAsync(default)).Embedded);

        var variant = await db.ProductVariants.FirstAsync(item => item.ProductId == id);
        var (price, stock) = (variant.Price, variant.StockQuantity);
        await db.ProductVariants.Where(item => item.Id == variant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Price, price + 1).SetProperty(item => item.StockQuantity, stock + 1));
        Assert.Equal(0, (await indexer.IndexAsync(default)).Embedded);

        var product = await db.Products.AsNoTracking().SingleAsync(item => item.Id == id);
        await db.Products.Where(item => item.Id == id).ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Description, product.Description + " עדכון"));
        try
        {
            Assert.Equal(1, (await indexer.IndexAsync(default)).Embedded);
        }
        finally
        {
            await db.ProductVariants.Where(item => item.Id == variant.Id).ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Price, price).SetProperty(item => item.StockQuantity, stock));
            await db.Products.Where(item => item.Id == id).ExecuteUpdateAsync(setters => setters.SetProperty(item => item.Description, product.Description));
        }
    }

    [Fact]
    public async Task EmbeddingServiceFailureIsReportedWithoutResults()
    {
        var result = await SearchAsync(new SearchFilters { Category = "shoes" }, WalkingPreference, provider: new FailingProvider(_mock));

        Assert.Equal("embedding_unavailable", result.Status);
        Assert.Empty(result.Results);
        Assert.Null(result.ReceiptId);
    }

    [Fact]
    public async Task NoEligibleProductsIsDistinguishedFromFailures()
    {
        var result = await SearchAsync(new SearchFilters { Category = "shoes", MaxPrice = 1 }, WalkingPreference);

        Assert.Equal("ok", result.Status);
        Assert.Equal("no_candidates", result.Ranking);
        Assert.Empty(result.Results);
    }

    [Fact]
    public async Task VertexModeNeverFallsBackToMockVectors()
    {
        var options = Options.Create(new EmbeddingOptions { Mode = "vertex", Project = "test-project", VertexEndpoint = "http://127.0.0.1:1" });
        var vertex = new VertexEmbeddingProvider(new HttpClient(), new StaticToken(), options, NullLogger<VertexEmbeddingProvider>.Instance);

        await Assert.ThrowsAsync<EmbeddingUnavailableException>(() => vertex.EmbedAsync(["נעליים"], EmbeddingTask.Query, default));
        var result = await SearchAsync(new SearchFilters { Category = "shoes" }, WalkingPreference, provider: vertex);
        // Mock vectors in the index are never compared with a vertex query: reported as missing, unscored.
        Assert.Equal("unranked_missing_embeddings", result.Ranking);
        Assert.All(result.Results, item => Assert.Null(item.SemanticScore));

        using var configured = Factory(("Embeddings:Mode", "vertex"), ("Embeddings:Project", "test-project"));
        using var unconfigured = Factory(("Embeddings:Mode", ""));
        Assert.IsType<VertexEmbeddingProvider>(configured.Services.CreateScope().ServiceProvider.GetRequiredService<IEmbeddingProvider>());
        Assert.IsType<DisabledEmbeddingProvider>(unconfigured.Services.CreateScope().ServiceProvider.GetRequiredService<IEmbeddingProvider>());
    }

    [Fact]
    public async Task PreferenceChangeMakesEarlierReceiptsStale()
    {
        const string message = "נעליים נוחות להליכה או אלגנטיות";
        await using var db = Db();
        var runId = await CreateRunAsync(db, new WorkingState { Filters = new SearchFilters { Category = "shoes" } }, message);
        var tools = Tools(db, _mock);

        var walking = await tools.SearchAsync(runId, [WalkingPreference], 3, default);
        var elegant = await tools.SearchAsync(runId, [new FilterChange { Field = "preference.feature", Op = "set", Value = "אלגנטי", Evidence = "אלגנטיות" }], 3, default);
        db.ChangeTracker.Clear();
        var run = await db.AgentRuns.AsNoTracking().SingleAsync(item => item.RunId == runId);
        var state = AgentJson.Deserialize<WorkingState>(run.WorkingStateJson);
        var receipts = AgentJson.Deserialize<List<ToolReceipt>>(run.ToolReceiptsJson);
        var validator = new FinalResponseValidator(db);

        Assert.Equal(2, state.FilterVersion);
        Assert.Equal("אלגנטי", receipts[^1].Preferences["feature"]);
        var onlyInFirst = walking.Results.SelectMany(item => item.Variants).Select(variant => variant.VariantId).Except(elegant.Results.SelectMany(item => item.Variants).Select(variant => variant.VariantId)).ToList();
        Assert.NotEmpty(onlyInFirst);
        await Assert.ThrowsAsync<ResponseValidationException>(() => validator.ValidateAsync(state, receipts,
            new AiChatResponse { ResponseType = ResponseTypes.Recommendations, RecommendedVariantIds = onlyInFirst }, default));
        var current = await validator.ValidateAsync(state, receipts,
            new AiChatResponse { ResponseType = ResponseTypes.Recommendations, RecommendedVariantIds = [elegant.Results[0].Variants[0].VariantId] }, default);
        // Accepted (current receipt). Without preference evidence it is shown as an alternative, not a recommendation.
        Assert.Single(current.Products.Concat(current.Alternatives));
    }

    private async Task<SmartShop.Api.Mcp.AgentSearchResult> SearchAsync(SearchFilters filters, FilterChange? preference, int limit = 10, IEmbeddingProvider? provider = null)
    {
        await using var db = Db();
        var runId = await CreateRunAsync(db, new WorkingState { Filters = filters }, WalkingMessage);
        return await Tools(db, provider ?? _mock).SearchAsync(runId, preference is null ? [] : [preference], limit, default);
    }

    private static AgentToolService Tools(SmartShopDbContext db, IEmbeddingProvider provider) =>
        new(db, new CatalogService(db), new AgentRunStore(db, TimeProvider.System), new SemanticRanker(db, provider));

    private static async Task<Guid> CreateRunAsync(SmartShopDbContext db, WorkingState state, string message)
    {
        var session = new ChatSession { Id = Guid.NewGuid(), OwnerTokenHash = new string('0', 64), ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
        db.ChatSessions.Add(session);
        await db.SaveChangesAsync();
        return (await new AgentRunStore(db, TimeProvider.System).CreateAsync(session.Id, 0, message, state, default)).RunId;
    }

    private async Task<int[]> ProductIdsAsync(params string[] names)
    {
        await using var db = Db();
        var ids = await db.Products.AsNoTracking().Where(item => names.Contains(item.Name)).ToDictionaryAsync(item => item.Name, item => item.Id);
        return names.Select(name => ids[name]).ToArray();
    }

    private SmartShopDbContext Db() => new(fixture.Options);

    private WebApplicationFactory<Program> Factory(params (string Key, string Value)[] settings) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:SmartShop", fixture.ConnectionString);
            foreach (var (key, value) in settings)
            {
                builder.UseSetting(key, value);
            }
        });

    private sealed class FailingProvider(IEmbeddingProvider inner) : IEmbeddingProvider
    {
        public string ModelId => inner.ModelId;
        public int Dimensions => inner.Dimensions;

        public Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> texts, EmbeddingTask task, CancellationToken cancellationToken) =>
            throw new EmbeddingUnavailableException("simulated outage");
    }

    private sealed class StaticToken : IAccessTokenSource
    {
        public Task<string> GetTokenAsync(CancellationToken cancellationToken) => Task.FromResult("test-token");
    }
}
