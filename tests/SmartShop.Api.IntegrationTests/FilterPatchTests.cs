using SmartShop.Api.Agent;
using Xunit;

namespace SmartShop.Api.IntegrationTests;

public sealed class FilterPatchTests
{
    private static readonly CatalogVocabulary Vocabulary = new(
        new HashSet<string> { "shoes", "shirts" },
        new HashSet<string> { "white", "black" },
        new HashSet<(string, string, string)> { ("38", "footwear", "EU"), ("39", "footwear", "EU"), ("M", "clothing", "INT") });

    private static readonly WorkingState Current = new()
    {
        Filters = new SearchFilters { Category = "shoes", Color = "white", Size = "38", MaxPrice = 300 }
    };

    [Fact]
    public void MissingFieldsKeepTheirValues()
    {
        var result = FilterPatcher.Apply(Current, [Change("color", "set", "black", "בשחור")], "ובשחור?", Vocabulary);

        Assert.True(result.IsValid);
        Assert.Equal(Current.Filters with { Color = "black" }, result.Filters);
        Assert.True(result.FiltersChanged);
    }

    [Fact]
    public void ClearRemovesOnlyTheRequestedFilter()
    {
        var result = FilterPatcher.Apply(Current, [Change("color", "clear", null, "לא משנה הצבע")], "לא משנה הצבע", Vocabulary);

        Assert.True(result.IsValid);
        Assert.Equal(Current.Filters with { Color = null }, result.Filters);
    }

    [Fact]
    public void KeepIsANoOp()
    {
        var result = FilterPatcher.Apply(Current, [Change("maxPrice", "keep", null, null)], "משהו", Vocabulary);

        Assert.True(result.IsValid);
        Assert.False(result.FiltersChanged);
    }

    [Theory]
    [InlineData("color", "clear", null, null, "missing evidence")]
    [InlineData("color", "clear", null, "לא משנה", "evidence not in message")]
    [InlineData("maxPrice", "set", "400", "עד 300", "number not in evidence")]
    [InlineData("color", "set", "purple", "סגול", "unknown slug")]
    [InlineData("brand", "set", "x", "ובשחור", "unknown field")]
    [InlineData("color", "remove", null, "ובשחור", "unknown op")]
    [InlineData("size", "set", "M", "ובשחור", "size not in evidence")]
    public void UnsupportedChangesAreRejectedWithoutSideEffects(string field, string op, string? value, string? evidence, string _)
    {
        var result = FilterPatcher.Apply(Current, [Change(field, op, value, evidence)], "ובשחור? עד 300", Vocabulary);

        Assert.False(result.IsValid);
        Assert.Equal(Current.Filters, result.Filters);
    }

    [Fact]
    public void ResultingFiltersMustBeConsistent()
    {
        var inverted = FilterPatcher.Apply(Current, [Change("minPrice", "set", "500", "מעל 500")], "מעל 500", Vocabulary);
        var wrongSizeType = FilterPatcher.Apply(Current, [Change("sizeType", "set", "clothing", "בגדים")], "בגדים", Vocabulary);
        var duplicate = FilterPatcher.Apply(Current, [Change("color", "set", "black", "שחור"), Change("color", "clear", null, "שחור")], "שחור", Vocabulary);

        Assert.False(inverted.IsValid);
        Assert.False(wrongSizeType.IsValid);
        Assert.False(duplicate.IsValid);
    }

    [Fact]
    public void ResetRequiresExplicitNewSearchIntent()
    {
        var withoutIntent = FilterPatcher.Apply(Current, [Change("all", "reset", null, "חולצות")], "חולצות", Vocabulary);
        var withIntent = FilterPatcher.Apply(Current,
            [Change("all", "reset", null, "חיפוש חדש"), Change("category", "set", "shirts", "חולצות")],
            "חיפוש חדש: חולצות", Vocabulary);

        Assert.False(withoutIntent.IsValid);
        Assert.True(withIntent.IsValid);
        Assert.True(withIntent.ResetApplied);
        Assert.Equal(new SearchFilters { Category = "shirts" }, withIntent.Filters);
    }

    private static readonly WorkingState WithPreference = new()
    {
        Filters = Current.Filters,
        Preferences = new Dictionary<string, string> { ["feature"] = "נוח להליכה" }
    };

    [Fact]
    public void PreferencesPersistWhenOnlyHardFiltersChange()
    {
        var result = FilterPatcher.Apply(WithPreference, [Change("color", "set", "black", "בשחור")], "ובשחור?", Vocabulary);

        Assert.True(result.IsValid);
        Assert.Equal("נוח להליכה", result.Preferences["feature"]);
        Assert.False(result.PreferencesChanged);
    }

    [Fact]
    public void PreferenceSetAndClearNeedEvidenceAndAreTracked()
    {
        var set = FilterPatcher.Apply(Current, [Change("preference.style", "set", "אלגנטי", "אלגנטיות")], "משהו אלגנטיות", Vocabulary);
        var unsupported = FilterPatcher.Apply(Current, [Change("preference.style", "set", "אלגנטי", "אלגנטי")], "נעליים", Vocabulary);
        var cleared = FilterPatcher.Apply(WithPreference, [Change("preference.feature", "clear", null, "בלי העדפות")], "בלי העדפות", Vocabulary);

        Assert.True(set.IsValid && set.PreferencesChanged && !set.FiltersChanged);
        Assert.False(unsupported.IsValid);
        Assert.True(cleared.IsValid && cleared.PreferencesChanged);
        Assert.Empty(cleared.Preferences);
        Assert.Equal(Current.Filters, cleared.Filters);
    }

    [Fact]
    public void ResetClearsPreferencesToo()
    {
        var result = FilterPatcher.Apply(WithPreference, [Change("all", "reset", null, "חיפוש חדש")], "חיפוש חדש", Vocabulary);

        Assert.True(result.IsValid);
        Assert.Empty(result.Preferences);
        Assert.True(result.Filters.IsEmpty);
    }

    private static FilterChange Change(string field, string op, string? value, string? evidence) =>
        new() { Field = field, Op = op, Value = value, Evidence = evidence };
}
