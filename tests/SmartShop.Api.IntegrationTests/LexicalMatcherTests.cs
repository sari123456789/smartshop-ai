using SmartShop.Api.Agent;
using SmartShop.Api.Semantic;
using Xunit;

namespace SmartShop.Api.IntegrationTests;

/// <summary>Deterministic term matching used by hybrid ranking and by evidence validation.</summary>
public sealed class LexicalMatcherTests
{
    [Theory]
    [InlineData("להליכה", "הליכה")]
    [InlineData("ונוחות", "נוחות")]
    [InlineData("נוחה", "נוחות")]
    [InlineData("קלות", "קל")]
    [InlineData("נעליים", "נעלי")]
    [InlineData("מרופדים", "מרופדת")]
    public void InflectedFormsMatch(string a, string b) => Assert.True(LexicalMatcher.WordsMatch(a, b));

    [Theory]
    [InlineData("קלאסי", "קל")]
    [InlineData("עור", "עורף")]
    [InlineData("שטוח", "שטח")]
    public void DifferentWordsDoNotMatch(string a, string b) => Assert.False(LexicalMatcher.WordsMatch(a, b));

    [Theory]
    [InlineData("נוחות", "נוחות", true)]
    [InlineData("נעלי הליכה רכות ונוחות", "נוחות להליכה", true)]
    [InlineData("להליכה נוחה בקיץ", "נוחות להליכה", true)]
    [InlineData("נוחות", "נוחות להליכה", false)]   // covers only one of two terms
    [InlineData("עמיד", "עמידות למים", false)]      // "durable" is not "waterproof"
    [InlineData("עור", "נוחות", false)]             // real text, unrelated to the preference
    [InlineData("נעלי ריצה קלות", "קלות", true)]
    public void EvidenceMustCoverEveryPreferenceTerm(string quote, string preference, bool expected) =>
        Assert.Equal(expected, LexicalMatcher.CoversPreference(quote, preference));

    [Theory]
    [InlineData("לא מתאים להליכה ממושכת", "להליכה ממושכת")]
    [InlineData("אינה נוחה", "נוחות")]
    [InlineData("ללא ריפוד, לא נוחות", "נוחות")]
    [InlineData("בלי נוחות", "נוחות")]
    public void NegatedTextIsNotEvidence(string quote, string preference) =>
        Assert.False(LexicalMatcher.CoversPreference(quote, preference));

    [Fact]
    public void QuoteTakenFromANegatedPassageIsNotAffirmed()
    {
        const string description = "נעל אופנתית אך לא מתאימה להליכה ממושכת. נוחה ליציאה קצרה.";

        // The words are in the text, but only inside "לא מתאימה ...".
        Assert.False(LexicalMatcher.IsAffirmedIn(description, "מתאימה להליכה ממושכת"));
        Assert.True(LexicalMatcher.IsAffirmedIn(description, "נוחה ליציאה קצרה"));
    }

    [Fact]
    public void NegatedMentionsDoNotRaiseTheLexicalScore()
    {
        var terms = LexicalMatcher.ContentTerms("נוחות");
        var idf = new Dictionary<string, double> { [terms[0]] = 1d };

        Assert.Equal(0d, LexicalMatcher.Score(terms, LexicalMatcher.AffirmedWords("לא נוחות במיוחד"), idf));
        Assert.Equal(1d, LexicalMatcher.Score(terms, LexicalMatcher.AffirmedWords("נוחות במיוחד"), idf));
    }

    [Fact]
    public void FunctionWordsAreNotPreferenceTerms() =>
        Assert.Equal(["נוחות"], LexicalMatcher.ContentTerms("אני מחפשת משהו עם נוחות"));

    [Fact]
    public void PhraseContainmentIsWholeWordAndWhitespaceInsensitive()
    {
        Assert.True(LexicalMatcher.ContainsPhrase("נעלי הליכה  רכות, ונוחות", "רכות ונוחות"));
        Assert.False(LexicalMatcher.ContainsPhrase("נעלי הליכה", "הליכ"));
    }

    [Fact]
    public void IdfDownWeightsTermsPresentInEveryCandidate()
    {
        var documents = new[] { LexicalMatcher.Words("נעלי ריצה קלות"), LexicalMatcher.Words("נעלי עור"), LexicalMatcher.Words("נעלי בד") };
        var terms = LexicalMatcher.ContentTerms("נעליים קלות");
        var idf = LexicalMatcher.InverseDocumentFrequency(terms, documents);

        var (shoesTerm, lightTerm) = (terms[0], terms[1]); // normalized forms of "נעליים" and "קלות"
        Assert.True(idf[lightTerm] > idf[shoesTerm]);
        Assert.Equal(1d, LexicalMatcher.Score(terms, documents[0], idf), precision: 6);
        Assert.True(LexicalMatcher.Score(terms, documents[1], idf) < 0.5);
    }
}

/// <summary>New search vs refine vs clear vs keep, driven by the existing evidence-based FilterPatch.</summary>
public sealed class ContextManagementTests
{
    private static readonly (string, string, string) Eu38 = ("38", "footwear", "EU");
    private static readonly (string, string, string) Medium = ("M", "clothing", "INT");
    private static readonly (string, string, string) OneSize = ("One Size", "bag", "INT");

    private static readonly CatalogVocabulary Vocabulary = new(
        new HashSet<string> { "shoes", "skirts", "bags" },
        new HashSet<string> { "white", "black" },
        new HashSet<(string, string, string)> { Eu38, Medium, OneSize },
        new Dictionary<string, IReadOnlySet<(string, string, string)>>
        {
            ["shoes"] = new HashSet<(string, string, string)> { Eu38 },
            ["skirts"] = new HashSet<(string, string, string)> { Medium },
            ["bags"] = new HashSet<(string, string, string)> { OneSize }
        },
        new Dictionary<string, IReadOnlySet<string>>
        {
            ["shoes"] = new HashSet<string> { "women", "men", "unisex" },
            ["skirts"] = new HashSet<string> { "women" },
            ["bags"] = new HashSet<string> { "women", "unisex" }
        });

    private static readonly WorkingState ComfortableShoes = new()
    {
        Filters = new SearchFilters { Category = "shoes", Color = "black", Size = "38", MaxPrice = 300 },
        Preferences = new Dictionary<string, string> { ["feature"] = "נוחות להליכה" }
    };

    [Fact]
    public void CategoryChangeStartsANewSearch() // scenario 9
    {
        var result = FilterPatcher.Apply(ComfortableShoes, [Change("category", "set", "skirts", "חצאית")], "חצאית", Vocabulary);

        Assert.True(result.IsValid);
        Assert.Equal(new SearchFilters { Category = "skirts" }, result.Filters);
        Assert.Empty(result.Preferences);
        Assert.Equal(["color", "size", "maxPrice", "preference.feature"], result.DroppedFields);
    }

    [Fact]
    public void ExplicitlyKeptFieldsCarryOverToTheNewCategory() // scenario 11
    {
        var result = FilterPatcher.Apply(ComfortableShoes,
            [Change("category", "set", "skirts", "חצאית"), Change("color", "keep", null, "באותו צבע")],
            "חצאית באותו צבע", Vocabulary);

        Assert.True(result.IsValid);
        Assert.Equal(new SearchFilters { Category = "skirts", Color = "black" }, result.Filters);
        Assert.DoesNotContain("color", result.DroppedFields);
    }

    [Fact]
    public void KeepWithoutEvidenceDoesNotCarryOver()
    {
        var result = FilterPatcher.Apply(ComfortableShoes,
            [Change("category", "set", "skirts", "חצאית"), Change("color", "keep", null, "בשחור")], "חצאית", Vocabulary);

        Assert.True(result.IsValid);
        Assert.Null(result.Filters.Color);
        Assert.Contains("color", result.DroppedFields);
    }

    [Fact]
    public void SizeThatTheNewCategoryDoesNotUseIsDroppedEvenWhenKept() // scenario 10
    {
        var result = FilterPatcher.Apply(ComfortableShoes,
            [Change("category", "set", "bags", "תיק"), Change("size", "keep", null, "באותה מידה")], "תיק באותה מידה", Vocabulary);

        Assert.True(result.IsValid);
        Assert.Null(result.Filters.Size);
        Assert.Contains("size", result.DroppedFields);
    }

    [Fact]
    public void ExplicitlyRequestedSizeThatDoesNotExistForTheCategoryIsRejected()
    {
        var result = FilterPatcher.Apply(new WorkingState { Filters = new SearchFilters { Category = "bags" } },
            [Change("size", "set", "38", "מידה 38")], "תיק במידה 38", Vocabulary);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, error => error.Contains("does not exist for category"));
    }

    [Fact]
    public void CarriedAudienceThatTheCategoryDoesNotUseIsDropped()
    {
        var state = new WorkingState { Filters = new SearchFilters { Category = "shoes", TargetAudience = "men" } };
        var result = FilterPatcher.Apply(state,
            [Change("category", "set", "skirts", "חצאית"), Change("targetAudience", "keep", null, "אותו קהל")], "חצאית לאותו קהל", Vocabulary);

        Assert.True(result.IsValid);
        Assert.Null(result.Filters.TargetAudience);
        Assert.Contains("targetAudience", result.DroppedFields);
    }

    [Fact]
    public void RefiningTheSameSearchKeepsEverything() // scenario 12
    {
        var state = new WorkingState { Filters = new SearchFilters { Category = "shoes", MaxPrice = 300 } };
        var result = FilterPatcher.Apply(state, [Change("color", "set", "black", "בצבע שחור")], "בצבע שחור", Vocabulary);

        Assert.True(result.IsValid);
        Assert.Equal(new SearchFilters { Category = "shoes", MaxPrice = 300, Color = "black" }, result.Filters);
        Assert.Empty(result.DroppedFields);
    }

    [Fact]
    public void SettingTheSameCategoryAgainIsNotANewSearch()
    {
        var result = FilterPatcher.Apply(ComfortableShoes, [Change("category", "set", "shoes", "נעליים")], "נעליים", Vocabulary);

        Assert.True(result.IsValid);
        Assert.Equal(ComfortableShoes.Filters, result.Filters);
        Assert.Equal("נוחות להליכה", result.Preferences["feature"]);
    }

    [Fact]
    public void RemovingThePriceLimitClearsOnlyThatField() // scenario 13
    {
        var result = FilterPatcher.Apply(ComfortableShoes, [Change("maxPrice", "clear", null, "לא משנה המחיר")], "לא משנה המחיר", Vocabulary);

        Assert.True(result.IsValid);
        Assert.Null(result.Filters.MaxPrice);
        Assert.Equal(ComfortableShoes.Filters with { MaxPrice = null }, result.Filters);
        Assert.Single(result.Preferences);
    }

    [Fact]
    public void ANewPreferenceOfTheSameKindReplacesTheOldOne() // scenario 8
    {
        var result = FilterPatcher.Apply(ComfortableShoes, [Change("preference.feature", "set", "לריצה", "בעצם לריצה")], "בעצם לריצה", Vocabulary);

        Assert.True(result.IsValid && result.PreferencesChanged);
        Assert.Equal("לריצה", Assert.Single(result.Preferences).Value);
        Assert.Equal(ComfortableShoes.Filters, result.Filters);
    }

    private static FilterChange Change(string field, string op, string? value, string? evidence) =>
        new() { Field = field, Op = op, Value = value, Evidence = evidence };
}
