using Microsoft.EntityFrameworkCore;
using SmartShop.Api.Agent;
using SmartShop.Api.Chat;
using SmartShop.Api.Data;
using SmartShop.Api.DTOs;
using SmartShop.Api.Mcp;
using SmartShop.Api.Models;
using SmartShop.Api.Semantic;
using SmartShop.Api.Services;
using Xunit;

namespace SmartShop.Api.IntegrationTests;

/// <summary>
/// Product-level retrieval, grounded recommendations and context switches against the seeded catalog.
/// Ranking quality with real Vertex embeddings is measured separately (eval/), not asserted here.
/// </summary>
public sealed class GroundedSearchTests(CatalogDatabaseFixture fixture) : IClassFixture<CatalogDatabaseFixture>, IAsyncLifetime
{
    private readonly MockEmbeddingProvider _mock = new();

    public async Task InitializeAsync()
    {
        await using var db = Db();
        await new ProductEmbeddingIndexer(db, _mock, TimeProvider.System).IndexAsync(default);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task SearchReturnsDistinctProductsWithAllTheirMatchingVariants()
    {
        var result = await SearchAsync("נעליים נוחות", new SearchFilters { Category = "shoes" }, Preference("נוחות"), limit: 4);

        Assert.Equal(4, result.Results.Count);
        Assert.Equal(result.Results.Count, result.Results.Select(item => item.ProductId).Distinct().Count());
        Assert.True(result.CandidateCount > result.Results.Count);
        Assert.True(result.HasMore);
        Assert.All(result.Results, item =>
        {
            Assert.NotEmpty(item.Variants);
            Assert.False(string.IsNullOrWhiteSpace(item.Description));
            Assert.NotEmpty(item.Tags);
            Assert.All(item.Variants, variant => Assert.True(variant.StockQuantity > 0));
        });
        // A product with several variants still occupies one slot (the old flat list allowed 3-4).
        Assert.Contains(result.Results, item => item.Variants.Count > 1);
    }

    [Fact]
    public async Task ShowMoreSkipsProductsAlreadyShown() // scenario 14
    {
        await using var db = Db();
        var first = await SearchAsync("נעליים", new SearchFilters { Category = "shoes" }, null, limit: 3);
        var shown = first.Results.Select(item => item.ProductId).ToList();
        var filters = new SearchFilters { Category = "shoes" };
        var state = new WorkingState { Filters = filters, SearchKey = SearchKeys.For(filters, new Dictionary<string, string>()), ShownProductIds = shown };

        var runId = await CreateRunAsync(db, state, "תראה לי עוד");
        var more = await Tools(db).SearchAsync(runId, [], 3, default, SearchIntents.More, "עוד");

        Assert.Equal("ok", more.Status);
        Assert.Equal(SearchIntents.More, more.Intent);
        Assert.NotEmpty(more.Results);
        Assert.Empty(more.Results.Select(item => item.ProductId).Intersect(shown));
        Assert.Equal(3, more.ExcludedShown);
    }

    [Fact]
    public async Task SwitchingCategoryDropsShoeContextAndFindsSkirts() // scenario 9, end to end through the tool
    {
        await using var db = Db();
        var state = new WorkingState
        {
            Filters = new SearchFilters { Category = "shoes", TargetAudience = "unisex" },
            Preferences = new Dictionary<string, string> { ["feature"] = "נוחות להליכה" }
        };
        var runId = await CreateRunAsync(db, state, "חצאית");

        var result = await Tools(db).SearchAsync(runId, [new FilterChange { Field = "category", Op = "set", Value = "skirts", Evidence = "חצאית" }], 5, default);

        Assert.Equal("ok", result.Status);
        Assert.NotEmpty(result.Results);
        Assert.All(result.Results, item => Assert.Equal("skirts", item.CategorySlug));
        Assert.Empty(result.Preferences);
        Assert.Equal(new SearchFilters { Category = "skirts" }, result.AppliedFilters);
        Assert.Equal(["targetAudience", "preference.feature"], result.DroppedFilters);
    }

    [Fact]
    public async Task WomenSearchIncludesUnisexProducts()
    {
        var result = await SearchAsync("נעליים לנשים", new SearchFilters { Category = "shoes", TargetAudience = "women" }, null, limit: 10);

        Assert.Contains(result.Results, item => item.TargetAudience == "unisex");
        Assert.DoesNotContain(result.Results, item => item.TargetAudience == "men");
    }

    // Scenarios 1-7: which hard-filtered candidates CAN be recommended as matching the preference, given only
    // their own description and tags. Empty sets mean the honest answer is "no grounded match".
    [Theory]
    [InlineData("shoes", null, null, null, "נוחות", new[] { "Classic Comfort", "Harbor Court", "Pebble Sandal" })]
    [InlineData("shoes", null, null, null, "קלות", new[] { "Northline Runner" })]
    [InlineData("shoes", null, null, null, "הליכה ממושכת", new string[0])]
    [InlineData("bags", null, null, null, "מתאים לנסיעות", new string[0])]
    [InlineData("shoes", null, null, 200, "נוחות", new[] { "Pebble Sandal" })]
    [InlineData("shoes", "black", "38", null, "נוחות", new[] { "Classic Comfort" })]
    [InlineData("shoes", null, null, null, "עמידות למים", new string[0])]
    public async Task OnlyProductsWithOwnCatalogEvidenceCanMatchThePreference(string category, string? color, string? size, int? maxPrice, string preference, string[] expected)
    {
        var filters = new SearchFilters { Category = category, Color = color, Size = size, MaxPrice = maxPrice };
        var result = await SearchAsync(preference, filters, Preference(preference), limit: 10);

        var groundable = result.Results.Where(item => item.Tags.Append(item.Description).Any(text => LexicalMatcher.CoversPreference(text, preference)));
        Assert.NotEmpty(result.Results);
        Assert.Equal(expected.Order(), groundable.Select(item => item.Name).Order());
    }

    [Fact]
    public async Task ValidatorMarksOnlyVerifiedEvidenceAsAMatch()
    {
        var (state, receipts, results) = await SearchAndLoadAsync("נעליים נוחות", Preference("נוחות"));
        var classic = Variant(results, "Classic Comfort");
        var harbor = Variant(results, "Harbor Court");
        var velora = Variant(results, "Velora Street");

        var decision = await Validator().ValidateAsync(state, receipts, Recommend(
            (classic, "נוחות"),      // own tag, covers the preference
            (harbor, "סוליה מרופדת"), // real text of Harbor Court, but not about "נוחות"
            (velora, "")), default);

        // Verified evidence -> recommendation; everything else -> alternatives that still pass every hard filter.
        Assert.Equal(ResponseTypes.Recommendations, decision.ResponseType);
        var recommended = Assert.Single(decision.Products);
        Assert.Equal("Classic Comfort", recommended.Name);
        Assert.Equal(PreferenceMatches.Matched, recommended.PreferenceMatch);
        Assert.Equal("נוחות", recommended.MatchReason);
        Assert.Equal(["Harbor Court", "Velora Street"], decision.Alternatives.Select(card => card.Name));
        Assert.All(decision.Alternatives, card => Assert.Equal(PreferenceMatches.Unverified, card.PreferenceMatch));
        Assert.All(decision.Alternatives, card => Assert.Null(card.MatchReason));
        Assert.Equal([1, 2, 3], decision.Products.Concat(decision.Alternatives).Select(card => card.Position));
        Assert.Equal([ResultKind.Exact, ResultKind.Alternative, ResultKind.Alternative], decision.NewResults!.Select(item => item.Kind));
        Assert.DoesNotContain("כל הדרישות", decision.Message);
        Assert.Contains("חלופות", decision.Message);
    }

    [Fact]
    public async Task EvidenceCopiedFromAnotherProductIsRejected() // scenario 15
    {
        var (state, receipts, results) = await SearchAndLoadAsync("נעליים נוחות", Preference("נוחות"));
        var velora = Variant(results, "Velora Street");

        // Pebble Sandal's real text, attributed to Velora Street.
        var decision = await Validator().ValidateAsync(state, receipts, Recommend((velora, "להליכה נוחה בקיץ")), default);

        Assert.Empty(decision.Products);
        Assert.Equal(ResponseTypes.Alternatives, decision.ResponseType);
        Assert.Equal(PreferenceMatches.Unverified, Assert.Single(decision.Alternatives).PreferenceMatch);
        Assert.StartsWith("לא מצאתי מוצר", decision.Message);
    }

    [Fact]
    public async Task RealButIrrelevantQuoteIsNotEvidence() // scenario 16
    {
        var (state, receipts, results) = await SearchAndLoadAsync("נעליים נוחות", Preference("נוחות"));
        var morrow = Variant(results, "Morrow Loafer");

        // "עור" is in Morrow Loafer's own tags but says nothing about comfort.
        var decision = await Validator().ValidateAsync(state, receipts, Recommend((morrow, "עור")), default);

        Assert.Empty(decision.Products);
        Assert.Equal(PreferenceMatches.Unverified, Assert.Single(decision.Alternatives).PreferenceMatch);
    }

    [Fact]
    public async Task WithoutPreferencesTheMessageClaimsOnlyTheHardFilters()
    {
        var (state, receipts, results) = await SearchAndLoadAsync("נעליים", null);

        var decision = await Validator().ValidateAsync(state, receipts, Recommend((results[0].Variants[0].VariantId, "")), default);

        Assert.StartsWith("מצאתי מוצר אחד שעומד בכל המסננים:", decision.Message);
        Assert.Null(Assert.Single(decision.Products).PreferenceMatch);
    }

    // ---- ראיות לכל העדפה בנפרד (במקום Any) ----

    [Fact]
    public async Task EveryPreferenceNeedsItsOwnEvidence() // תרחיש פרודקשן: העדפה אחת אומתה וכל המוצר סומן "מתאים"
    {
        var (state, receipts, results) = await SearchAndLoadAsync("נעליים נוחות וקלות", Preference("נוחות"), Preference("קלות", "preference.style"));
        var classic = Variant(results, "Classic Comfort");

        // רק "נוחות" מאומת ל-Classic Comfort; על "קלות" אין ראיה בטקסט שלו.
        var decision = await Validator().ValidateAsync(state, receipts, Recommend((classic, "נוחות")), default);

        Assert.Empty(decision.Products);
        Assert.Equal(ResponseTypes.Alternatives, decision.ResponseType);
        var card = Assert.Single(decision.Alternatives);
        Assert.Equal(PreferenceMatches.Partial, card.PreferenceMatch);
        Assert.Equal(["נוחות"], card.VerifiedPreferences);
        Assert.Equal(["קלות"], card.UnverifiedPreferences);
        Assert.Contains("בכל ההעדפות", decision.Message);
    }

    [Fact]
    public async Task ExplicitPerPreferenceEvidenceMakesAFullMatch()
    {
        var (state, receipts, results) = await SearchAndLoadAsync("נעליים קלות, נושם", Preference("קלות"), Preference("נושם", "preference.style"));
        var runner = Variant(results, "Northline Runner");

        var decision = await Validator().ValidateAsync(state, receipts, new AiChatResponse
        {
            ResponseType = ResponseTypes.Recommendations,
            RecommendedVariantIds = [runner],
            RecommendationEvidence = [new(runner, "נעלי ריצה קלות", "preference.feature"), new(runner, "נושם", "preference.style")]
        }, default);

        var card = Assert.Single(decision.Products);
        Assert.Equal(PreferenceMatches.Matched, card.PreferenceMatch);
        Assert.Empty(card.UnverifiedPreferences!);
    }

    [Fact]
    public async Task EvidenceTaggedForAnotherPreferenceDoesNotCount()
    {
        var (state, receipts, results) = await SearchAndLoadAsync("נעליים קלות, נושם", Preference("קלות"), Preference("נושם", "preference.style"));
        var runner = Variant(results, "Northline Runner");

        // ציטוט אמיתי שמכסה "קלות", אבל המודל שייך אותו להעדפה style.
        var decision = await Validator().ValidateAsync(state, receipts, new AiChatResponse
        {
            ResponseType = ResponseTypes.Recommendations,
            RecommendedVariantIds = [runner],
            RecommendationEvidence = [new(runner, "נעלי ריצה קלות", "preference.style")]
        }, default);

        Assert.Equal(PreferenceMatches.Unverified, Assert.Single(decision.Alternatives).PreferenceMatch);
    }

    [Fact]
    public async Task LimitationCompoundPreferenceNeedsOneQuoteCoveringEveryTerm()
    {
        // מגבלה מתועדת: "נוחות וקלות" כהעדפה אחת דורשת ציטוט אחד שמכיל את שתי המילים. במוצר שבו "נוחות" מופיעה
        // אבל "קלות" לא - הכול unverified, ולא "חלקי". פיצול לשני שדות (feature + style) נותן partial, אבל זה
        // ניצול של שדה style לתכונה שאינה סגנון: עד ארבע תכונות (שדה לכל סוג) ולא שתיים מאותו סוג.
        var (state, receipts, results) = await SearchAndLoadAsync("נעליים נוחות וקלות", Preference("נוחות וקלות"));
        var classic = Variant(results, "Classic Comfort");
        var compound = await Validator().ValidateAsync(state, receipts, Recommend((classic, "נוחות")), default);
        Assert.Equal(PreferenceMatches.Unverified, Assert.Single(compound.Alternatives).PreferenceMatch);

        var (splitState, splitReceipts, splitResults) = await SearchAndLoadAsync("נעליים נוחות וקלות", Preference("נוחות"), Preference("קלות", "preference.style"));
        var split = await Validator().ValidateAsync(splitState, splitReceipts, Recommend((Variant(splitResults, "Classic Comfort"), "נוחות")), default);
        Assert.Equal(PreferenceMatches.Partial, Assert.Single(split.Alternatives).PreferenceMatch);
    }

    [Fact]
    public async Task NegatedQuoteIsNotEvidence()
    {
        var (state, receipts, results) = await SearchAndLoadAsync("נעליים קלות", Preference("קלות"));
        var runner = Variant(results, "Northline Runner");

        var decision = await Validator().ValidateAsync(state, receipts, Recommend((runner, "לא קלות")), default);

        Assert.Empty(decision.Products);
        Assert.Equal(PreferenceMatches.Unverified, Assert.Single(decision.Alternatives).PreferenceMatch);
    }

    private static FilterChange Preference(string value, string field) =>
        new() { Field = field, Op = "set", Value = value, Evidence = value };

    private static FilterChange Preference(string value) =>
        new() { Field = "preference.feature", Op = "set", Value = value, Evidence = value };

    private static int Variant(IReadOnlyList<AgentProductItem> results, string name) =>
        results.Single(item => item.Name == name).Variants[0].VariantId;

    private static AiChatResponse Recommend(params (int VariantId, string Quote)[] picks) => new()
    {
        ResponseType = ResponseTypes.Recommendations,
        RecommendedVariantIds = picks.Select(pick => pick.VariantId).ToList(),
        RecommendationEvidence = picks.Select(pick => new RecommendationEvidence(pick.VariantId, pick.Quote)).ToList()
    };

    private async Task<(WorkingState State, List<ToolReceipt> Receipts, IReadOnlyList<AgentProductItem> Results)> SearchAndLoadAsync(string message, params FilterChange?[] preferences)
    {
        await using var db = Db();
        var runId = await CreateRunAsync(db, new WorkingState { Filters = new SearchFilters { Category = "shoes" } }, message);
        var result = await Tools(db).SearchAsync(runId, (preferences ?? []).OfType<FilterChange>().ToArray(), 10, default);
        Assert.True(result.Status == "ok", string.Join(" | ", result.Errors));
        db.ChangeTracker.Clear();
        var run = await db.AgentRuns.AsNoTracking().SingleAsync(item => item.RunId == runId);
        return (AgentJson.Deserialize<WorkingState>(run.WorkingStateJson), AgentJson.Deserialize<List<ToolReceipt>>(run.ToolReceiptsJson), result.Results);
    }

    private async Task<AgentSearchResult> SearchAsync(string message, SearchFilters filters, FilterChange? preference, int limit)
    {
        await using var db = Db();
        var runId = await CreateRunAsync(db, new WorkingState { Filters = filters }, message);
        return await Tools(db).SearchAsync(runId, preference is null ? [] : [preference], limit, default);
    }

    private AgentToolService Tools(SmartShopDbContext db) =>
        new(db, new CatalogService(db), new AgentRunStore(db, TimeProvider.System), new SemanticRanker(db, _mock));

    private FinalResponseValidator Validator() => new(Db());

    private static async Task<Guid> CreateRunAsync(SmartShopDbContext db, WorkingState state, string message)
    {
        var session = new ChatSession { Id = Guid.NewGuid(), OwnerTokenHash = new string('0', 64), ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
        db.ChatSessions.Add(session);
        await db.SaveChangesAsync();
        return (await new AgentRunStore(db, TimeProvider.System).CreateAsync(session.Id, 0, message, state, default)).RunId;
    }

    private SmartShopDbContext Db() => new(fixture.Options);
}
