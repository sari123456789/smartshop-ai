using System.Text.Json;
using SmartShop.Api.Agent;
using Xunit;

namespace SmartShop.Api.IntegrationTests;

/// <summary>
/// ריבוי קטגוריות בקבוצת מסננים משותפת: היקף (Categories / AllCategories), ראיה לכל קטגוריה, הוספה/הסרה/החלפה,
/// דרישות שאינן ניתנות לייצוג משותף, השוואה לפי תוכן ותאימות JSON לסשנים ולגרסה הקודמת.
/// "המודל המתוסרט" כאן הוא רשימת השינויים שנשלחת ל-FilterPatcher, כולל טעויות מכוונות.
/// </summary>
public sealed class MultiCategoryTests
{
    private static readonly CatalogVocabulary Vocabulary = new(
        new HashSet<string> { "shoes", "shirts", "coats", "bags" },
        new HashSet<string> { "white", "black" },
        new HashSet<(string, string, string)> { ("38", "footwear", "EU"), ("M", "clothing", "INT"), ("One Size", "bag", "ONE") },
        CategorySizes: new Dictionary<string, IReadOnlySet<(string, string, string)>>
        {
            ["shoes"] = new HashSet<(string, string, string)> { ("38", "footwear", "EU") },
            ["shirts"] = new HashSet<(string, string, string)> { ("M", "clothing", "INT") },
            ["coats"] = new HashSet<(string, string, string)> { ("M", "clothing", "INT") },
            ["bags"] = new HashSet<(string, string, string)> { ("One Size", "bag", "ONE") }
        },
        CategoryNames: new Dictionary<string, string> { ["shoes"] = "נעליים", ["shirts"] = "חולצות", ["coats"] = "מעילים", ["bags"] = "תיקים" },
        ColorNames: new Dictionary<string, string> { ["white"] = "לבן", ["black"] = "שחור" });

    private static FilterChange Categories(string op, string evidence, params string[] values) =>
        new() { Field = "category", Op = op, Values = values, Evidence = evidence };

    private static FilterChange Set(string field, string value, string evidence) =>
        new() { Field = field, Op = "set", Value = value, Evidence = evidence };

    private static WorkingState With(SearchFilters filters) => new() { Filters = filters };

    [Fact]
    public void ListOfCategoriesIsBrowsedTogether()
    {
        // המודל לא שלח שינויים; ההודעה היא רשימת קטגוריות בלבד -> browse_all על שלושתן.
        var result = FilterPatcher.Apply(new WorkingState(), [], "אני רוצה חולצות, מעילים ונעליים", Vocabulary);

        Assert.True(result.IsValid, string.Join(" | ", result.Errors));
        Assert.Equal(SearchIntents.BrowseAll, result.Intent);
        Assert.Equal(["coats", "shirts", "shoes"], result.Filters.Categories);
        Assert.False(result.Filters.AllCategories);
    }

    [Fact]
    public void WholeCatalogIsExplicitAndDifferentFromNoScope()
    {
        var result = FilterPatcher.Apply(new WorkingState(), [], "תראי לי את כל הקטלוג", Vocabulary);

        Assert.True(result.IsValid);
        Assert.True(result.Filters.AllCategories);
        Assert.Null(result.Filters.Categories);
        Assert.True(result.Filters.HasScope);
        Assert.False(new SearchFilters().HasScope);   // "טרם הוגדר" אינו "כל הקטלוג"
    }

    [Fact]
    public void WholeCatalogWithSharedFilters()
    {
        var result = FilterPatcher.Apply(new WorkingState(), [
            new FilterChange { Field = "category", Op = "set", Value = "all", Evidence = "כל המוצרים" },
            Set("color", "black", "השחורים"), Set("maxPrice", "200", "עד 200")], "כל המוצרים השחורים עד 200 שקל", Vocabulary);

        Assert.True(result.IsValid, string.Join(" | ", result.Errors));
        Assert.Equal(new SearchFilters { AllCategories = true, Color = "black", MaxPrice = 200 }, result.Filters);
    }

    [Fact]
    public void AllCategoryRequiresAnExplicitWholeCatalogRequest()
    {
        var result = FilterPatcher.Apply(new WorkingState(), [new FilterChange { Field = "category", Op = "set", Value = "all", Evidence = "שחורים" }],
            "משהו שחורים", Vocabulary);

        Assert.Equal(["category_not_in_evidence"], result.ErrorCodes);
    }

    [Fact]
    public void SeveralCategoriesWithASharedColor()
    {
        var result = FilterPatcher.Apply(new WorkingState(), [Categories("set", "נעליים וחולצות", "shoes", "shirts"), Set("color", "white", "לבנות")],
            "נעליים וחולצות לבנות", Vocabulary);

        Assert.True(result.IsValid, string.Join(" | ", result.Errors));
        Assert.Equal(new SearchFilters { Categories = ["shirts", "shoes"], Color = "white" }, result.Filters);
    }

    [Fact]
    public void ARequestedCategoryIsNeverDroppedSilently()
    {
        // הלקוחה ביקשה נעליים וחולצות; המודל שלח רק נעליים.
        var result = FilterPatcher.Apply(new WorkingState(), [Categories("set", "נעליים", "shoes"), Set("color", "white", "לבנות")],
            "נעליים וחולצות לבנות", Vocabulary);

        Assert.Equal(["category_mismatch"], result.ErrorCodes);
        Assert.Contains("'shirts'", result.Errors[0]);
    }

    [Fact]
    public void AddingACategoryKeepsTheSharedFilters()
    {
        var result = FilterPatcher.Apply(With(new SearchFilters { Categories = ["shirts"], Color = "black" }),
            [Categories("add", "גם מעילים", "coats")], "תוסיפי גם מעילים", Vocabulary);

        Assert.True(result.IsValid, string.Join(" | ", result.Errors));
        Assert.Equal(new SearchFilters { Categories = ["coats", "shirts"], Color = "black" }, result.Filters);
    }

    [Fact]
    public void RemovingACategoryNeedsItToBeMentioned()
    {
        var state = With(new SearchFilters { Categories = ["coats", "shirts", "shoes"] });

        var removed = FilterPatcher.Apply(state, [Categories("remove", "בלי חולצות", "shirts")], "בלי חולצות", Vocabulary);
        Assert.True(removed.IsValid, string.Join(" | ", removed.Errors));
        Assert.Equal(["coats", "shoes"], removed.Filters.Categories);

        var unmentioned = FilterPatcher.Apply(state, [Categories("remove", "בלי", "coats")], "בלי חולצות", Vocabulary);
        Assert.Equal(["category_not_in_evidence"], unmentioned.ErrorCodes);
    }

    [Fact]
    public void ReplacingWithASubsetKeepsTheSharedFilters()
    {
        var result = FilterPatcher.Apply(With(new SearchFilters { Categories = ["shirts", "shoes"], Color = "white" }),
            [Categories("set", "רק נעליים", "shoes")], "בעצם רק נעליים", Vocabulary);

        Assert.True(result.IsValid, string.Join(" | ", result.Errors));
        Assert.Equal(new SearchFilters { Categories = ["shoes"], Color = "white" }, result.Filters);
    }

    [Fact]
    public void ReplacingWithADisjointSetIsANewSearch()
    {
        var result = FilterPatcher.Apply(With(new SearchFilters { Categories = ["shirts", "shoes"], Color = "white" }),
            [Categories("set", "תיקים", "bags")], "תיקים", Vocabulary);

        Assert.True(result.IsValid, string.Join(" | ", result.Errors));
        Assert.Equal(new SearchFilters { Categories = ["bags"] }, result.Filters);
    }

    [Theory]
    [InlineData("לא חולצות, רק נעליים")]   // חולצות בשלילה
    [InlineData("נעליים")]                  // תיקים לא נאמרו
    public void NegatedOrUnrequestedCategoriesAreRejected(string message)
    {
        string[] values = message.StartsWith("לא") ? ["shirts", "shoes"] : ["shoes", "bags"];
        var result = FilterPatcher.Apply(new WorkingState(), [Categories("set", message, values)], message, Vocabulary);

        Assert.Equal(["category_not_in_evidence"], result.ErrorCodes);
    }

    [Theory]
    [InlineData("נעליים לבנות עד 300 וחולצה שחורה עד 150", "white", "300")]
    [InlineData("נעליים וחולצות לבנות או שחורות", "white", null)]
    public void DifferentRequirementsPerCategoryAreNotMerged(string message, string color, string? maxPrice)
    {
        List<FilterChange> changes = [Categories("set", message, "shoes", "shirts"), Set("color", color, "לבנות")];
        if (maxPrice is not null)
        {
            changes.Add(Set("maxPrice", maxPrice, $"עד {maxPrice}"));
        }
        var result = FilterPatcher.Apply(new WorkingState(), changes, message, Vocabulary);

        Assert.Equal(["conflicting_requirements"], result.ErrorCodes);
    }

    [Fact]
    public void ASizeThatIsNotSharedByAllCategoriesIsRejected()
    {
        var result = FilterPatcher.Apply(new WorkingState(), [Categories("set", "נעליים וחולצות", "shoes", "shirts"), Set("size", "38", "מידה 38")],
            "נעליים וחולצות במידה 38", Vocabulary);

        Assert.Equal(["size_not_shared"], result.ErrorCodes);
    }

    [Fact]
    public void ExcludingFromTheWholeCatalogIsReportedNotGuessed()
    {
        var result = FilterPatcher.Apply(With(new SearchFilters { AllCategories = true }),
            [Categories("remove", "בלי חולצות", "shirts")], "בלי חולצות", Vocabulary);

        Assert.Equal(["unsupported_exclusion"], result.ErrorCodes);
    }

    [Theory]
    [InlineData("אני רוצה נעליים וגם חולצות וגם מעילים")]
    [InlineData("נעליים וכן חולצות ומעילים")]
    public void ListsJoinedWithConnectorWordsAreRecognized(string message)
    {
        Assert.Equal(["coats", "shirts", "shoes"], FilterPatcher.ListedCategories(message, Vocabulary));
        // כיסוי: המודל שכח את המעילים -> נדחה, לא משמיטים בשקט.
        var partial = FilterPatcher.Apply(new WorkingState(), [Categories("set", message, "shoes", "shirts")], message, Vocabulary);
        Assert.Equal(["category_mismatch"], partial.ErrorCodes);
        // ובלי שינויים מהמודל - רשימה בלבד היא עיון בשלושתן.
        var browse = FilterPatcher.Apply(new WorkingState(), [], message, Vocabulary);
        Assert.Equal(["coats", "shirts", "shoes"], browse.Filters.Categories);
    }

    [Fact]
    public void MentioningTwoCategoriesIsNotAlwaysAListRequest()
    {
        // "תיק שמתאים לנעליים": נעליים מוזכרות אבל אינן מבוקשות - אין כפייה.
        var result = FilterPatcher.Apply(With(new SearchFilters { Categories = ["bags"] }), [], "תיק שמתאים לנעליים", Vocabulary);

        Assert.True(result.IsValid, string.Join(" | ", result.Errors));
        Assert.Equal(["bags"], result.Filters.Categories);
    }

    // ---- מבנה הנתונים: השוואה, מפתח, JSON ותאימות ----

    [Fact]
    public void CategoriesAreComparedByContentAndOrderDoesNotChangeTheSearchKey()
    {
        var a = new SearchFilters { Categories = ["shoes", "coats", "shoes"], Color = "black" };
        var b = new SearchFilters { Categories = ["coats", "shoes"], Color = "black" };

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.Equal(SearchKeys.For(a, new Dictionary<string, string>()), SearchKeys.For(b, new Dictionary<string, string>()));
        Assert.NotEqual(SearchKeys.For(a, new Dictionary<string, string>()),
            SearchKeys.For(new SearchFilters { AllCategories = true, Color = "black" }, new Dictionary<string, string>()));
    }

    [Fact]
    public void LegacySingleCategoryJsonIsReadAsAOneItemSet()
    {
        var legacy = AgentJson.Deserialize<SearchFilters>("""{"category":"shoes","color":"black","maxPrice":300}""");

        Assert.Equal(["shoes"], legacy.Categories);
        Assert.Equal("shoes", legacy.Category);
        Assert.Equal(new SearchFilters { Categories = ["shoes"], Color = "black", MaxPrice = 300 }, legacy);
    }

    [Fact]
    public void NewJsonRoundTripsAndStaysReadableByThePreviousVersion()
    {
        var multi = new SearchFilters { Categories = ["shoes", "coats"], Color = "white" };
        var json = AgentJson.Serialize(multi);

        Assert.Equal(multi, AgentJson.Deserialize<SearchFilters>(json));
        // הגרסה הקודמת מכירה רק "category": בסשן מרובה קטגוריות היא רואה "אין קטגוריה" (לא קטגוריה שגויה).
        var previous = JsonSerializer.Deserialize<PreviousVersionFilters>(json, AgentJson.Options)!;
        Assert.Null(previous.Category);
        Assert.Equal("white", previous.Color);
        // סשן חד-קטגורי ממשיך לעבוד בגרסה הקודמת כמו קודם.
        Assert.Equal("shoes", JsonSerializer.Deserialize<PreviousVersionFilters>(AgentJson.Serialize(new SearchFilters { Categories = ["shoes"] }), AgentJson.Options)!.Category);
    }

    [Fact]
    public void AfterARollbackWriteTheNewVersionReadsOnlyWhatThePreviousVersionWrote()
    {
        // v8 כתב כמה קטגוריות -> Rollback ל-v7 עדכן את הסשן (כותב רק category) -> חזרה ל-v8: אין שאריות של הקבוצה הישנה.
        var writtenByPrevious = JsonSerializer.Serialize(new PreviousVersionFilters { Category = "bags", Color = "black" }, AgentJson.Options);
        var read = AgentJson.Deserialize<SearchFilters>(writtenByPrevious);

        Assert.Equal(new SearchFilters { Categories = ["bags"], Color = "black" }, read);
    }

    /// <summary>הצורה של SearchFilters בגרסה הקודמת (קטגוריה יחידה), לבדיקת תאימות.</summary>
    private sealed record PreviousVersionFilters
    {
        public string? Category { get; init; }
        public string? Color { get; init; }
        public string? Size { get; init; }
        public decimal? MaxPrice { get; init; }
    }
}
