using SmartShop.Api.Agent;
using Xunit;

namespace SmartShop.Api.IntegrationTests;

/// <summary>
/// בדיקות שכבת הכוונה (intent) ב-FilterPatcher: כל כוונה דורשת ציטוט שתומך בה, וכשהמודל שולח refine
/// למרות בקשה מפורשת (איפוס, ניקוי העדפות, "כל ה...", "עוד") - C# מתקן באופן דטרמיניסטי.
/// "מודל מתוסרט" = הקלט כאן מדמה מודל שטועה בכוונה.
/// </summary>
public sealed class SearchIntentTests
{
    private static readonly CatalogVocabulary Vocabulary = new(
        new HashSet<string> { "shoes", "skirts" },
        new HashSet<string> { "white", "black" },
        new HashSet<(string, string, string)> { ("38", "footwear", "EU"), ("M", "clothing", "INT") },
        CategoryNames: new Dictionary<string, string> { ["shoes"] = "נעליים", ["skirts"] = "חצאיות" });

    private static readonly WorkingState Skirts = new()
    {
        Filters = new SearchFilters { Category = "skirts", Color = "black", MaxPrice = 300 },
        Preferences = new Dictionary<string, string> { ["feature"] = "קלילות", ["style"] = "אלגנטי" }
    };

    [Theory]
    [InlineData("בוא נתחיל חיפוש חדש")]
    [InlineData("תאפס הכל ונתחיל מההתחלה")]
    [InlineData("נקה הכל")]
    public void ExplicitResetIsHonouredEvenWhenTheModelSendsRefine(string message)
    {
        var result = FilterPatcher.Apply(Skirts, [], message, Vocabulary, SearchIntents.Refine);

        Assert.True(result.IsValid);
        Assert.Equal(SearchIntents.Reset, result.Intent);
        Assert.True(result.Filters.IsEmpty);
        Assert.Empty(result.Preferences);
        Assert.True(result.ResetApplied);
    }

    [Fact]
    public void ClearPreferencesKeepsEveryHardFilter()
    {
        // המודל שלח refine בלי שינויים; ההודעה מבקשת במפורש להסיר העדפות.
        var result = FilterPatcher.Apply(Skirts, [], "בלי העדפות בבקשה", Vocabulary);

        Assert.True(result.IsValid);
        Assert.Equal(SearchIntents.ClearPreferences, result.Intent);
        Assert.Equal(Skirts.Filters, result.Filters);
        Assert.Empty(result.Preferences);
        Assert.Contains("preference.feature", result.DroppedFields);
    }

    [Fact]
    public void DeclaredClearPreferencesWithSupportingEvidenceIsAccepted()
    {
        var result = FilterPatcher.Apply(Skirts, [], "תתעלם מההעדפות שלי", Vocabulary, SearchIntents.ClearPreferences, "תתעלם מההעדפות");

        Assert.True(result.IsValid);
        Assert.Equal(Skirts.Filters, result.Filters);
        Assert.Empty(result.Preferences);
    }

    [Fact]
    public void ResetWhoseEvidenceDoesNotExpressAResetIsRejected()
    {
        var result = FilterPatcher.Apply(Skirts, [], "חצאיות בשחור", Vocabulary, SearchIntents.Reset, "חצאיות");

        Assert.False(result.IsValid);
        Assert.Equal(["intent_not_supported"], result.ErrorCodes);
        Assert.Equal(Skirts.Filters, result.Filters);
        Assert.Equal(Skirts.Preferences, result.Preferences);
    }

    [Theory]
    [InlineData(null, "intent_evidence_missing")]
    [InlineData("עוד", "intent_evidence_missing")] // לא מופיע בהודעה
    [InlineData("חצאיות", "intent_not_supported")]
    public void MoreRequiresEvidenceThatAsksForMore(string? evidence, string code)
    {
        var result = FilterPatcher.Apply(Skirts, [], "חצאיות בשחור", Vocabulary, SearchIntents.More, evidence);

        Assert.False(result.IsValid);
        Assert.Equal([code], result.ErrorCodes);
    }

    [Fact]
    public void MoreWithFilterChangesIsRejected()
    {
        var result = FilterPatcher.Apply(Skirts, [new FilterChange { Field = "color", Op = "set", Value = "white", Evidence = "בלבן" }],
            "עוד בלבן", Vocabulary, SearchIntents.More, "עוד");

        Assert.False(result.IsValid);
        Assert.Equal(["more_with_changes"], result.ErrorCodes);
    }

    [Fact]
    public void MoreCueWithRealChangesIsARefinementNotANextPage()
    {
        var result = FilterPatcher.Apply(Skirts, [new FilterChange { Field = "color", Op = "set", Value = "white", Evidence = "בלבן" }],
            "תראי עוד בלבן", Vocabulary);

        Assert.True(result.IsValid);
        Assert.Equal(SearchIntents.Refine, result.Intent);
        Assert.Equal("white", result.Filters.Color);
    }

    [Fact]
    public void MoreCueWithoutChangesBecomesMore()
    {
        var result = FilterPatcher.Apply(Skirts, [], "תראי לי עוד", Vocabulary);

        Assert.True(result.IsValid);
        Assert.Equal(SearchIntents.More, result.Intent);
        Assert.Equal(Skirts.Filters, result.Filters);
        Assert.Equal(Skirts.Preferences, result.Preferences);
    }

    [Theory]
    [InlineData("כל החצאיות")]
    [InlineData("תראי לי את כל החצאיות")]
    [InlineData("חצאיות")]
    public void BrowseAllKeepsOnlyTheCategory(string message)
    {
        var result = FilterPatcher.Apply(Skirts, [], message, Vocabulary);

        Assert.True(result.IsValid);
        Assert.Equal(SearchIntents.BrowseAll, result.Intent);
        Assert.Equal(new SearchFilters { Category = "skirts" }, result.Filters);
        Assert.Empty(result.Preferences);
    }

    [Fact]
    public void CategoryWithAnAttributeIsNotBrowseAll()
    {
        var result = FilterPatcher.Apply(Skirts, [new FilterChange { Field = "color", Op = "set", Value = "white", Evidence = "לבנות" }],
            "חצאיות לבנות", Vocabulary);

        Assert.True(result.IsValid);
        Assert.Equal(SearchIntents.Refine, result.Intent);
        Assert.Equal(Skirts.Filters with { Color = "white" }, result.Filters);
    }

    [Fact]
    public void NewSearchInTheSameCategoryStartsFromScratch()
    {
        var result = FilterPatcher.Apply(Skirts, [new FilterChange { Field = "maxPrice", Op = "set", Value = "200", Evidence = "עד 200" }],
            "חיפוש אחר: חצאיות עד 200", Vocabulary, SearchIntents.NewSearch, "חצאיות");

        Assert.True(result.IsValid);
        Assert.Equal(new SearchFilters { Category = "skirts", MaxPrice = 200 }, result.Filters);
        Assert.Empty(result.Preferences);
    }

    [Fact]
    public void ClearingOneFieldStaysARefinement()
    {
        var result = FilterPatcher.Apply(Skirts, [new FilterChange { Field = "maxPrice", Op = "clear", Evidence = "לא משנה המחיר" }],
            "לא משנה המחיר", Vocabulary);

        Assert.True(result.IsValid);
        Assert.Equal(SearchIntents.Refine, result.Intent);
        Assert.Equal(Skirts.Filters with { MaxPrice = null }, result.Filters);
        Assert.Equal(Skirts.Preferences, result.Preferences);
    }

    [Theory]
    [InlineData("בואי נתחיל חיפוש חדש", true)]
    [InlineData("תאפס הכל ונתחיל מההתחלה", true)]
    [InlineData("אני לא רוצה חיפוש חדש", false)]
    [InlineData("בלי לאפס, רק בשחור", false)]
    [InlineData("לא להתחיל מחדש בבקשה", false)]
    public void ResetCueIsNegationAware(string message, bool expected) =>
        Assert.Equal(expected, IntentCues.IsReset(message));

    [Theory]
    [InlineData("כל הקטלוג")]          // אין סוג מוצר בראיה
    [InlineData("לא נעליים")]          // סוג מוצר בשלילה
    public void CategoryMustBeAffirmedInItsEvidence(string evidence)
    {
        var result = FilterPatcher.Apply(new WorkingState(), [new FilterChange { Field = "category", Op = "set", Value = "shoes", Evidence = evidence }],
            $"תראי לי {evidence}", Vocabulary);

        Assert.False(result.IsValid);
        Assert.Equal(["category_not_in_evidence"], result.ErrorCodes);
    }

    [Fact]
    public void CategoryNamedInTheEvidenceIsAccepted()
    {
        var result = FilterPatcher.Apply(new WorkingState(), [new FilterChange { Field = "category", Op = "set", Value = "shoes", Evidence = "נעליים" }],
            "נעליים לבנות", Vocabulary);

        Assert.True(result.IsValid);
        Assert.Equal("shoes", result.Filters.Category);
    }

    // ---- מגבלה: כמה תכונות מאותו סוג ----

    [Fact]
    public void TwoValuesForTheSamePreferenceFieldAreRejected()
    {
        // יש שדה אחד לכל סוג העדפה (style / occasion / material / feature). "נוחות וקלות" כשתי תכונות feature - נדחה.
        var result = FilterPatcher.Apply(Skirts, [
            new FilterChange { Field = "preference.feature", Op = "set", Value = "נוחות", Evidence = "נוחות" },
            new FilterChange { Field = "preference.feature", Op = "set", Value = "קלות", Evidence = "קלות" }], "נוחות וקלות", Vocabulary);

        Assert.False(result.IsValid);
        Assert.Equal(["duplicate_field"], result.ErrorCodes);
    }

    // ---- שאלה כללית שמזכירה קטגוריה אינה "כל ה..." ----

    [Theory]
    [InlineData("למה אתם מוכרים חצאיות?")]
    [InlineData("מה ההבדל בין חצאיות לנעליים?")]
    public void GeneralQuestionNamingACategoryIsNotBrowseAll(string message)
    {
        var result = FilterPatcher.Apply(Skirts, [], message, Vocabulary);

        Assert.True(result.IsValid);
        Assert.Equal(SearchIntents.Refine, result.Intent);
        Assert.Equal(Skirts.Filters, result.Filters);
        Assert.Equal(Skirts.Preferences, result.Preferences);
    }

    [Theory]
    [InlineData("לא רוצה להתחיל מחדש", false)]
    [InlineData("בואי נתחיל מחדש ונחפש נעליים לבנות", true)]
    [InlineData("בואי נתחיל מחדש, לא בשחור", true)]
    public void ResetInCompoundSentences(string message, bool expected) =>
        Assert.Equal(expected, IntentCues.IsReset(message));

    [Fact]
    public void ResetAndNewSearchInOneMessageClearsThenApplies()
    {
        var result = FilterPatcher.Apply(Skirts, [
            new FilterChange { Field = "category", Op = "set", Value = "shoes", Evidence = "נעליים" },
            new FilterChange { Field = "color", Op = "set", Value = "white", Evidence = "לבנות" }],
            "בואי נתחיל מחדש ונחפש נעליים לבנות", Vocabulary);

        Assert.True(result.IsValid);
        Assert.Equal(SearchIntents.Reset, result.Intent);
        Assert.True(result.ResetApplied);
        Assert.Equal(new SearchFilters { Category = "shoes", Color = "white" }, result.Filters);
        Assert.Empty(result.Preferences);
    }

    [Fact]
    public void UnknownIntentIsRejected()
    {
        var result = FilterPatcher.Apply(Skirts, [], "משהו", Vocabulary, "delete_everything", "משהו");

        Assert.False(result.IsValid);
        Assert.Equal(["unknown_intent"], result.ErrorCodes);
    }

    [Fact]
    public void EveryRejectionCarriesAFixedReasonCode()
    {
        var result = FilterPatcher.Apply(Skirts, [new FilterChange { Field = "color", Op = "set", Value = "white" }], "בלבן", Vocabulary);

        Assert.Equal(["evidence_missing"], result.ErrorCodes);
    }

    [Fact]
    public void SearchKeyChangesWithFiltersOrPreferencesButNotWithOrder()
    {
        var a = SearchKeys.For(Skirts.Filters, new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" });
        var b = SearchKeys.For(Skirts.Filters, new Dictionary<string, string> { ["b"] = "2", ["a"] = "1" });
        var c = SearchKeys.For(Skirts.Filters with { Color = "white" }, new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" });
        var d = SearchKeys.For(Skirts.Filters, new Dictionary<string, string> { ["a"] = "1" });

        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
        Assert.NotEqual(a, d);
    }
}
