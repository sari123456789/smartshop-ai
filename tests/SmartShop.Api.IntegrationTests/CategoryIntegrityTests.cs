using Microsoft.EntityFrameworkCore;
using SmartShop.Api.Agent;
using SmartShop.Api.Chat;
using SmartShop.Api.Data;
using SmartShop.Api.Mcp;
using SmartShop.Api.Models;
using SmartShop.Api.Semantic;
using SmartShop.Api.Services;
using Xunit;

namespace SmartShop.Api.IntegrationTests;

/// <summary>
/// Hard-filter invariants that must hold whatever the model does: the category the user names is the one that is
/// searched, and nothing outside the active hard filters is ever shown, as a recommendation or as an alternative.
/// Every ordered pair of catalog categories is exercised, with category names read from the database.
/// </summary>
public sealed class CategoryIntegrityTests(CatalogDatabaseFixture fixture) : IClassFixture<CatalogDatabaseFixture>, IAsyncLifetime
{
    private readonly MockEmbeddingProvider _mock = new();

    public async Task InitializeAsync()
    {
        await using var db = Db();
        await new ProductEmbeddingIndexer(db, _mock, TimeProvider.System).IndexAsync(default);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ModelThatForgetsTheNewCategoryNeverSearchesThePreviousOne()
    {
        var names = await CategoryNamesAsync();
        foreach (var (previous, requested) in Pairs(names.Keys))
        {
            await using var db = Db();
            var state = new WorkingState { Filters = new SearchFilters { Category = previous }, Preferences = new() { ["feature"] = "קלות" } };
            var runId = await CreateRunAsync(db, state, names[requested]);

            // המודל "שכח" לשנות קטגוריה (לא שלח שינויים). הודעה שהיא רק שם קטגוריה = browse_all דטרמיניסטי:
            // C# עובר לקטגוריה שנאמרה ומנקה את ההעדפות - אף פעם לא מחפש בקטגוריה הקודמת.
            var forgot = await Tools(db).SearchAsync(runId, [], 5, default);
            Assert.True(forgot.Status == "ok", $"{previous} -> {requested}: {forgot.Status}");
            Assert.Equal(SearchIntents.BrowseAll, forgot.Intent);
            Assert.Equal(requested, forgot.AppliedFilters.Category);
            Assert.Empty(forgot.Preferences);
            Assert.All(forgot.Results, item => Assert.Equal(requested, item.CategorySlug));

            // המודל שולח במפורש את הקטגוריה הקודמת: נדחה, כי הראיה ("names[requested]") לא מזכירה את הקטגוריה שנשלחה.
            await using var db2 = Db();
            var runId2 = await CreateRunAsync(db2, state, names[requested]);
            var wrong = await Tools(db2).SearchAsync(runId2, [new FilterChange { Field = "category", Op = "set", Value = previous, Evidence = names[requested] }], 5, default);
            Assert.True(wrong.Status == "rejected", $"{previous} -> {requested}: {wrong.Status}");
            Assert.Contains(wrong.Errors, error => error.StartsWith("[category_not_in_evidence]") && error.Contains($"'{previous}'"));
            Assert.Empty(wrong.Results);
        }
    }

    [Fact]
    public async Task WrongCategoryInANewSessionIsRejected()
    {
        var names = await CategoryNamesAsync();
        foreach (var (wrong, requested) in Pairs(names.Keys))
        {
            await using var db = Db();
            var runId = await CreateRunAsync(db, new WorkingState(), names[requested]);

            var result = await Tools(db).SearchAsync(runId, [Set("category", wrong, names[requested])], 5, default);

            Assert.True(result.Status == "rejected", $"asked {requested}, model sent {wrong}: {result.Status}");
        }
    }

    [Fact]
    public async Task RecommendationsAndAlternativesStayInsideTheRequestedCategory()
    {
        var names = await CategoryNamesAsync();
        foreach (var (previous, requested) in Pairs(names.Keys))
        {
            await using var db = Db();
            var state = new WorkingState { Filters = new SearchFilters { Category = previous }, Preferences = new() { ["feature"] = "קלות" } };
            var runId = await CreateRunAsync(db, state, $"{names[requested]} קלות");

            var result = await Tools(db).SearchAsync(runId,
                [Set("category", requested, names[requested]), Set("preference.feature", "קלות", "קלות")], 10, default);
            Assert.Equal("ok", result.Status);
            Assert.All(result.Results, item => Assert.Equal(requested, item.CategorySlug));

            // Recommend every returned variant, with and without evidence: verified ones become recommendations,
            // the rest alternatives. Both lists must be in the requested category.
            var (runState, receipts) = await LoadAsync(runId);
            var picks = result.Results.Select(item => item.Variants[0].VariantId).ToList();
            var decision = await new FinalResponseValidator(Db()).ValidateAsync(runState, receipts, new AiChatResponse
            {
                ResponseType = ResponseTypes.Recommendations,
                RecommendedVariantIds = picks,
                RecommendationEvidence = picks.Select(id => new RecommendationEvidence(id, "קלות")).ToList()
            }, default);
            Assert.All(decision.Products.Concat(decision.Alternatives), card => Assert.Equal(names[requested], card.Category));
        }
    }

    [Fact]
    public async Task PriceAndColorAlternativesNeverLeaveTheCategory()
    {
        var names = await CategoryNamesAsync();
        foreach (var category in names.Keys)
        {
            foreach (var (relaxation, filters) in new[]
            {
                ("price", new SearchFilters { Category = category, MaxPrice = 100 }),
                ("color", new SearchFilters { Category = category, Color = "green" })
            })
            {
                await using var db = Db();
                var runId = await CreateRunAsync(db, new WorkingState { Filters = filters }, names[category]);
                var alternatives = await Tools(db).FindAlternativesAsync(runId, relaxation, default);

                Assert.All(alternatives.Alternatives, item => Assert.Equal(category, item.Variant.CategorySlug));
                if (alternatives.Alternatives.Count == 0)
                {
                    continue;
                }
                var (state, receipts) = await LoadAsync(runId);
                var decision = await new FinalResponseValidator(Db()).ValidateAsync(state, receipts, new AiChatResponse
                {
                    ResponseType = ResponseTypes.Alternatives,
                    AlternativeVariantIds = alternatives.Alternatives.Select(item => item.Variant.VariantId).ToList()
                }, default);
                Assert.All(decision.Alternatives, card => Assert.Equal(names[category], card.Category));
            }
        }
    }

    [Fact]
    public async Task RejectedSearchLeavesConversationStateUntouched()
    {
        await using var db = Db();
        var state = new WorkingState { Filters = new SearchFilters { Category = "skirts", Color = "black" }, Preferences = new() { ["feature"] = "קלות" } };
        var runId = await CreateRunAsync(db, state, "נעליים קלות");

        var result = await Tools(db).SearchAsync(runId, [Set("preference.feature", "קלות", "קלות")], 5, default);
        var (after, receipts) = await LoadAsync(runId);

        Assert.Equal("rejected", result.Status);
        Assert.Contains("Set category to 'shoes'", Assert.Single(result.Errors));
        Assert.Equal(state.Filters, after.Filters);
        Assert.Equal(state.Preferences, after.Preferences);
        Assert.Equal(0, after.FilterVersion);
        Assert.Empty(receipts); // nothing was searched, so nothing can be recommended from this call
    }

    [Fact]
    public async Task AlternativesForAStaleCategoryAreRefused()
    {
        await using var db = Db();
        var runId = await CreateRunAsync(db, new WorkingState { Filters = new SearchFilters { Category = "skirts", MaxPrice = 100 } }, "נעליים עד 100");

        var error = await Assert.ThrowsAsync<System.ComponentModel.DataAnnotations.ValidationException>(
            () => Tools(db).FindAlternativesAsync(runId, "price", default));
        Assert.Contains("'shoes'", error.Message);
    }

    [Theory]
    [InlineData("ובשחור?", "color", "black", "בשחור")]
    [InlineData("נעליים בשחור", "color", "black", "בשחור")]
    [InlineData("עד 300", "maxPrice", "300", "עד 300")]
    [InlineData("לא משנה המחיר", "maxPrice", null, "לא משנה המחיר")]
    public async Task OrdinaryFollowUpsAreNotAffectedByTheGuard(string message, string field, string? value, string evidence)
    {
        var vocabulary = await VocabularyAsync();
        var state = new WorkingState { Filters = new SearchFilters { Category = "shoes", MaxPrice = 400 } };
        var change = new FilterChange { Field = field, Op = value is null ? "clear" : "set", Value = value, Evidence = evidence };

        var result = FilterPatcher.Apply(state, [change], message, vocabulary);

        Assert.True(result.IsValid, string.Join("; ", result.Errors));
        Assert.Equal("shoes", result.Filters.Category);
    }

    [Fact]
    public async Task DiagnosticLogsContainNoUserTextOrModelValues()
    {
        await using var db = Db();
        const string marker = "זיהוימיוחד";
        var logger = new CapturingLogger();
        var tools = new AgentToolService(db, new CatalogService(db), new AgentRunStore(db, TimeProvider.System), new SemanticRanker(db, _mock), logger);

        var rejectedRun = await CreateRunAsync(db, new WorkingState { Filters = new SearchFilters { Category = "skirts" } }, $"נעליים {marker}");
        await tools.SearchAsync(rejectedRun, [Set("color", marker, marker)], 5, default);
        var okRun = await CreateRunAsync(db, new WorkingState(), $"נעליים {marker}");
        await tools.SearchAsync(okRun, [Set("category", "shoes", "נעליים"), Set("preference.feature", marker, marker)], 5, default);

        Assert.Equal(2, logger.Messages.Count);
        Assert.All(logger.Messages, message => Assert.DoesNotContain(marker, message));
        Assert.All(logger.Messages, message => Assert.DoesNotContain("נעליים", message));
        Assert.Contains(logger.Messages, message => message.Contains("rejected") && message.Contains("namedCategory=shoes"));
        Assert.Contains(logger.Messages, message => message.Contains("category=shoes") && message.Contains("preferences=1"));
    }

    private sealed class CapturingLogger : Microsoft.Extensions.Logging.ILogger<AgentToolService>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Messages.Add(formatter(state, exception));
    }

    [Theory]
    [InlineData("נעל קלה", "shoes")]
    [InlineData("נעליים קלות", "shoes")]
    [InlineData("חצאית", "skirts")]
    [InlineData("חולצה לבנה", "shirts")]
    [InlineData("מעיל לחורף", "coats")]
    [InlineData("תיק צד", "bags")]
    [InlineData("לא נעליים, חצאית", "skirts")]
    public async Task SingularPluralAndNegatedMentionsResolveToOneCategory(string message, string expected)
    {
        var vocabulary = await VocabularyAsync();
        Assert.Equal([expected], FilterPatcher.NamedCategories(message, vocabulary));
    }

    [Fact]
    public async Task MessagesNamingTwoCategoriesAreNotForced()
    {
        var vocabulary = await VocabularyAsync();
        Assert.Equal(2, FilterPatcher.NamedCategories("תיק שמתאים לנעליים", vocabulary).Count);

        var state = new WorkingState { Filters = new SearchFilters { Category = "bags" } };
        var result = FilterPatcher.Apply(state, [], "תיק שמתאים לנעליים", vocabulary);
        Assert.True(result.IsValid);
    }

    private static IEnumerable<(string From, string To)> Pairs(IEnumerable<string> categories) =>
        categories.SelectMany(from => categories.Where(to => to != from).Select(to => (from, to)));

    private static FilterChange Set(string field, string value, string evidence) =>
        new() { Field = field, Op = "set", Value = value, Evidence = evidence };

    private async Task<Dictionary<string, string>> CategoryNamesAsync()
    {
        await using var db = Db();
        return await db.Categories.AsNoTracking().ToDictionaryAsync(category => category.Slug, category => category.NameHe);
    }

    private async Task<CatalogVocabulary> VocabularyAsync()
    {
        await using var db = Db();
        return await CatalogVocabulary.LoadAsync(db, default);
    }

    private async Task<(WorkingState, List<ToolReceipt>)> LoadAsync(Guid runId)
    {
        await using var db = Db();
        var run = await db.AgentRuns.AsNoTracking().SingleAsync(item => item.RunId == runId);
        return (AgentJson.Deserialize<WorkingState>(run.WorkingStateJson), AgentJson.Deserialize<List<ToolReceipt>>(run.ToolReceiptsJson));
    }

    private AgentToolService Tools(SmartShopDbContext db) =>
        new(db, new CatalogService(db), new AgentRunStore(db, TimeProvider.System), new SemanticRanker(db, _mock));

    private static async Task<Guid> CreateRunAsync(SmartShopDbContext db, WorkingState state, string message)
    {
        var session = new ChatSession { Id = Guid.NewGuid(), OwnerTokenHash = new string('0', 64), ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
        db.ChatSessions.Add(session);
        await db.SaveChangesAsync();
        return (await new AgentRunStore(db, TimeProvider.System).CreateAsync(session.Id, 0, message, state, default)).RunId;
    }

    private SmartShopDbContext Db() => new(fixture.Options);
}
