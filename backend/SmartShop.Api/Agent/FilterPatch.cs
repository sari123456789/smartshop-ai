using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SmartShop.Api.Data;

namespace SmartShop.Api.Agent;

public static class FilterOperation
{
    public const string Set = "set";
    public const string Clear = "clear";
    public const string Keep = "keep";
    public const string Reset = "reset";
}

public sealed record FilterChange
{
    [Description("Hard filter: category, color, size, sizeType, sizeSystem, targetAudience, minPrice, maxPrice. Soft preference (ranking only, never filters): preference.style (e.g. elegant), preference.occasion (e.g. work, summer), preference.material (e.g. leather), preference.feature (e.g. comfortable for walking, lightweight). Write preference values in the user's own Hebrew words. Use 'all' only with op 'reset'.")]
    public required string Field { get; init; }

    [Description("One of: set, clear, keep, reset.")]
    public required string Op { get; init; }

    [Description("New value for 'set'. Catalog slugs in English (e.g. white, shoes) or a number for prices.")]
    public string? Value { get; init; }

    [Description("Exact substring copied from the CURRENT user message that justifies this change. Required for set, clear and reset.")]
    public string? Evidence { get; init; }
}

/// <summary>Allowed catalog values, loaded from the database.</summary>
public sealed record CatalogVocabulary(
    IReadOnlySet<string> Categories,
    IReadOnlySet<string> Colors,
    IReadOnlySet<(string Value, string SizeType, string SizeSystem)> Sizes)
{
    public static readonly IReadOnlySet<string> TargetAudiences = new HashSet<string>(["women", "men", "unisex"]);

    public static async Task<CatalogVocabulary> LoadAsync(SmartShopDbContext db, CancellationToken cancellationToken)
    {
        var categories = await db.Categories.AsNoTracking().Select(category => category.Slug).ToListAsync(cancellationToken);
        var colors = await db.Colors.AsNoTracking().Select(color => color.Slug).ToListAsync(cancellationToken);
        var sizes = await db.Sizes.AsNoTracking()
            .Select(size => new { size.Value, size.SizeType, size.SizeSystem })
            .ToListAsync(cancellationToken);
        return new CatalogVocabulary(
            categories.ToHashSet(StringComparer.Ordinal),
            colors.ToHashSet(StringComparer.Ordinal),
            sizes.Select(size => (size.Value, size.SizeType, size.SizeSystem)).ToHashSet());
    }
}

public sealed record FilterPatchResult(SearchFilters Filters, Dictionary<string, string> Preferences, bool FiltersChanged, bool PreferencesChanged, bool ResetApplied, IReadOnlyList<string> Errors)
{
    public bool IsValid => Errors.Count == 0;
}

/// <summary>
/// Validates and applies model-proposed filter changes. Fields that are not mentioned keep their values.
/// Evidence substring matching is a guardrail against obviously unsupported changes; it does not prove
/// that the model understood the Hebrew message correctly.
/// </summary>
public static partial class FilterPatcher
{
    public const int MaxChanges = 12;
    private const decimal MaxPriceValue = 1_000_000m;

    private static readonly string[] HardFields = ["category", "color", "size", "sizeType", "sizeSystem", "targetAudience", "minPrice", "maxPrice"];
    private static readonly string[] PreferenceFields = ["preference.style", "preference.occasion", "preference.material", "preference.feature"];
    public const int MaxPreferences = 4;
    // Explicit new-search phrases required before the model may reset approved filters.
    private static readonly string[] ResetPhrases = ["חיפוש חדש", "מההתחלה", "מחדש", "לאפס", "אפס", "נקה הכל", "נקי הכל", "new search", "start over"];

    public static FilterPatchResult Apply(WorkingState state, IReadOnlyList<FilterChange>? changes, string userMessage, CatalogVocabulary vocabulary)
    {
        var errors = new List<string>();
        var filters = state.Filters;
        var preferences = new Dictionary<string, string>(state.Preferences);
        var resetApplied = false;
        changes ??= [];

        if (changes.Count > MaxChanges)
        {
            return Fail(state, $"At most {MaxChanges} changes are allowed.");
        }

        var duplicates = changes.GroupBy(change => change.Field, StringComparer.Ordinal).Where(group => group.Count() > 1).Select(group => group.Key).ToArray();
        if (duplicates.Length > 0)
        {
            return Fail(state, $"Each field may appear once: {string.Join(", ", duplicates)}.");
        }

        var normalizedMessage = Normalize(userMessage);
        foreach (var change in changes.OrderBy(change => change.Op == FilterOperation.Reset ? 0 : 1))
        {
            var op = change.Op?.Trim().ToLowerInvariant();
            var field = change.Field?.Trim() ?? "";

            if (op == FilterOperation.Keep)
            {
                continue;
            }
            if (op is not (FilterOperation.Set or FilterOperation.Clear or FilterOperation.Reset))
            {
                errors.Add($"Unknown op '{change.Op}' for field '{field}'.");
                continue;
            }
            if (!HasEvidence(change.Evidence, normalizedMessage))
            {
                errors.Add($"'{op}' on '{field}' requires evidence copied from the current user message.");
                continue;
            }

            if (op == FilterOperation.Reset)
            {
                if (field != "all")
                {
                    errors.Add("reset must use field 'all'.");
                }
                else if (!state.ResetAuthorizedByUser && !ResetPhrases.Any(phrase => Normalize(change.Evidence!).Contains(phrase, StringComparison.Ordinal)))
                {
                    errors.Add("reset requires an explicit new-search request from the user.");
                }
                else
                {
                    filters = new SearchFilters();
                    preferences.Clear();
                    resetApplied = true;
                }
                continue;
            }

            if (PreferenceFields.Contains(field))
            {
                var key = field["preference.".Length..];
                if (op == FilterOperation.Clear)
                {
                    preferences.Remove(key);
                }
                else if (string.IsNullOrWhiteSpace(change.Value) || change.Value.Length > 100)
                {
                    errors.Add($"'{field}' needs a value of at most 100 characters.");
                }
                else
                {
                    preferences[key] = change.Value.Trim();
                }
                continue;
            }

            if (!HardFields.Contains(field))
            {
                errors.Add($"Unknown field '{field}'.");
                continue;
            }

            if (op == FilterOperation.Clear)
            {
                filters = With(filters, field, null, null);
                continue;
            }

            var error = ValidateValue(field, change.Value, change.Evidence!, vocabulary, out var text, out var number);
            if (error is not null)
            {
                errors.Add(error);
                continue;
            }
            filters = With(filters, field, text, number);
        }

        if (filters.MinPrice.HasValue && filters.MaxPrice.HasValue && filters.MinPrice > filters.MaxPrice)
        {
            errors.Add("minPrice must be less than or equal to maxPrice.");
        }
        if (filters.Size is not null && !vocabulary.Sizes.Any(size =>
                size.Value == filters.Size
                && (filters.SizeType is null || size.SizeType == filters.SizeType)
                && (filters.SizeSystem is null || size.SizeSystem == filters.SizeSystem)))
        {
            errors.Add("The size, sizeType and sizeSystem combination does not exist in the catalog.");
        }

        if (errors.Count > 0)
        {
            return Fail(state, [.. errors]);
        }

        if (preferences.Count > MaxPreferences)
        {
            return Fail(state, $"At most {MaxPreferences} soft preferences are allowed.");
        }

        var preferencesChanged = preferences.Count != state.Preferences.Count
            || preferences.Any(pair => !state.Preferences.TryGetValue(pair.Key, out var value) || value != pair.Value);
        return new FilterPatchResult(filters, preferences, filters != state.Filters, preferencesChanged, resetApplied, []);
    }

    private static string? ValidateValue(string field, string? value, string evidence, CatalogVocabulary vocabulary, out string? text, out decimal? number)
    {
        text = null;
        number = null;
        var trimmed = value?.Trim();
        if (string.IsNullOrEmpty(trimmed))
        {
            return $"'set' on '{field}' requires a value.";
        }

        switch (field)
        {
            case "minPrice" or "maxPrice":
                if (!decimal.TryParse(trimmed, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) || parsed < 0 || parsed > MaxPriceValue)
                {
                    return $"'{field}' must be a number between 0 and 1,000,000.";
                }
                // The number itself must appear in the user's words, e.g. "עד 300".
                if (!Digits().Matches(evidence).Any(match => decimal.Parse(match.Value, CultureInfo.InvariantCulture) == parsed))
                {
                    return $"The evidence for '{field}' must contain the number {trimmed}.";
                }
                number = parsed;
                return null;
            case "size":
                if (!vocabulary.Sizes.Any(size => size.Value.Equals(trimmed, StringComparison.OrdinalIgnoreCase)))
                {
                    return $"Unknown size '{trimmed}'.";
                }
                if (!evidence.Contains(trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return $"The evidence for 'size' must contain '{trimmed}'.";
                }
                text = vocabulary.Sizes.First(size => size.Value.Equals(trimmed, StringComparison.OrdinalIgnoreCase)).Value;
                return null;
            default:
                var allowed = field switch
                {
                    "category" => vocabulary.Categories,
                    "color" => vocabulary.Colors,
                    "sizeType" => vocabulary.Sizes.Select(size => size.SizeType).ToHashSet(),
                    "sizeSystem" => vocabulary.Sizes.Select(size => size.SizeSystem).ToHashSet(),
                    _ => CatalogVocabulary.TargetAudiences
                };
                if (!allowed.Contains(trimmed))
                {
                    return $"'{trimmed}' is not an allowed value for '{field}'. Allowed: {string.Join(", ", allowed.Order())}.";
                }
                text = trimmed;
                return null;
        }
    }

    private static SearchFilters With(SearchFilters filters, string field, string? text, decimal? number) => field switch
    {
        "category" => filters with { Category = text },
        "color" => filters with { Color = text },
        "size" => filters with { Size = text },
        "sizeType" => filters with { SizeType = text },
        "sizeSystem" => filters with { SizeSystem = text },
        "targetAudience" => filters with { TargetAudience = text },
        "minPrice" => filters with { MinPrice = number },
        "maxPrice" => filters with { MaxPrice = number },
        _ => throw new ArgumentOutOfRangeException(nameof(field))
    };

    private static bool HasEvidence(string? evidence, string normalizedMessage)
    {
        var normalized = Normalize(evidence ?? "");
        return normalized.Length is > 0 and <= 200 && normalizedMessage.Contains(normalized, StringComparison.Ordinal);
    }

    private static string Normalize(string value) => Whitespace().Replace(value.Trim(), " ").ToLowerInvariant();

    private static FilterPatchResult Fail(WorkingState state, params string[] errors) =>
        new(state.Filters, state.Preferences, false, false, false, errors);

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"\d+(\.\d+)?")]
    private static partial Regex Digits();
}
