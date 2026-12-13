using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SmartShop.Api.Data;
using SmartShop.Api.Semantic;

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
/// <param name="CategorySizes">Size combinations that active products of each category actually use.</param>
/// <param name="CategoryAudiences">Target audiences that active products of each category actually use.</param>
/// <param name="CategoryNames">Hebrew display name of each category slug (from the Categories table).</param>
public sealed record CatalogVocabulary(
    IReadOnlySet<string> Categories,
    IReadOnlySet<string> Colors,
    IReadOnlySet<(string Value, string SizeType, string SizeSystem)> Sizes,
    IReadOnlyDictionary<string, IReadOnlySet<(string Value, string SizeType, string SizeSystem)>>? CategorySizes = null,
    IReadOnlyDictionary<string, IReadOnlySet<string>>? CategoryAudiences = null,
    IReadOnlyDictionary<string, string>? CategoryNames = null)
{
    public static readonly IReadOnlySet<string> TargetAudiences = new HashSet<string>(["women", "men", "unisex"]);

    public static async Task<CatalogVocabulary> LoadAsync(SmartShopDbContext db, CancellationToken cancellationToken)
    {
        var categoryNames = await db.Categories.AsNoTracking().ToDictionaryAsync(category => category.Slug, category => category.NameHe, cancellationToken);
        var categories = categoryNames.Keys.ToList();
        var colors = await db.Colors.AsNoTracking().Select(color => color.Slug).ToListAsync(cancellationToken);
        var sizes = await db.Sizes.AsNoTracking()
            .Select(size => new { size.Value, size.SizeType, size.SizeSystem })
            .ToListAsync(cancellationToken);
        var categorySizes = await db.ProductVariants.AsNoTracking()
            .Where(variant => variant.IsActive && variant.Product.IsActive)
            .Select(variant => new { variant.Product.Category.Slug, variant.Size.Value, variant.Size.SizeType, variant.Size.SizeSystem })
            .Distinct()
            .ToListAsync(cancellationToken);
        var categoryAudiences = await db.Products.AsNoTracking()
            .Where(product => product.IsActive)
            .Select(product => new { product.Category.Slug, product.TargetAudience })
            .Distinct()
            .ToListAsync(cancellationToken);
        return new CatalogVocabulary(
            categories.ToHashSet(StringComparer.Ordinal),
            colors.ToHashSet(StringComparer.Ordinal),
            sizes.Select(size => (size.Value, size.SizeType, size.SizeSystem)).ToHashSet(),
            categorySizes.GroupBy(row => row.Slug).ToDictionary(
                group => group.Key,
                group => (IReadOnlySet<(string, string, string)>)group.Select(row => (row.Value, row.SizeType, row.SizeSystem)).ToHashSet()),
            categoryAudiences.GroupBy(row => row.Slug).ToDictionary(
                group => group.Key,
                group => (IReadOnlySet<string>)group.Select(row => row.TargetAudience).ToHashSet(StringComparer.Ordinal)),
            categoryNames);
    }

    /// <summary>Women and men also see unisex products.</summary>
    public static bool AudienceIncludes(string requested, string productAudience) =>
        requested == productAudience || (requested is "women" or "men" && productAudience == "unisex");
}

public sealed record FilterPatchResult(SearchFilters Filters, Dictionary<string, string> Preferences, bool FiltersChanged, bool PreferencesChanged, bool ResetApplied, IReadOnlyList<string> Errors, IReadOnlyList<string>? Dropped = null)
{
    public IReadOnlyList<string> DroppedFields => Dropped ?? [];
    public bool IsValid => Errors.Count == 0;
}

/// <summary>
/// Validates and applies model-proposed filter changes. Fields that are not mentioned keep their values
/// (refine / continue), except when the category changes: that starts a new search topic, and only fields the
/// model explicitly keeps with evidence from the current message carry over (e.g. "in the same color").
/// Afterwards, carried-over filters that no active product of the category uses are dropped and reported.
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
        var newTopic = IsNewTopic(state, changes, normalizedMessage);
        if (newTopic)
        {
            filters = new SearchFilters();
            preferences.Clear();
        }
        var explicitlySet = new HashSet<string>(StringComparer.Ordinal);

        foreach (var change in changes.OrderBy(change => change.Op == FilterOperation.Reset ? 0 : 1))
        {
            var op = change.Op?.Trim().ToLowerInvariant();
            var field = change.Field?.Trim() ?? "";

            if (op == FilterOperation.Keep)
            {
                // Within a topic nothing changes; across a topic change, an evidenced keep carries the old value over.
                if (newTopic && HasEvidence(change.Evidence, normalizedMessage))
                {
                    if (HardFields.Contains(field))
                    {
                        filters = With(filters, field, TextOf(state.Filters, field), NumberOf(state.Filters, field));
                    }
                    else if (PreferenceFields.Contains(field) && state.Preferences.TryGetValue(field["preference.".Length..], out var kept))
                    {
                        preferences[field["preference.".Length..]] = kept;
                    }
                }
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
            explicitlySet.Add(field);
        }

        // Deterministic guard against the model searching a different category than the user just named.
        var named = NamedCategories(userMessage, vocabulary);
        if (errors.Count == 0 && named.Count == 1 && filters.Category != named[0])
        {
            errors.Add($"The current message names the category '{named[0]}', but the resulting filters search " +
                $"'{filters.Category ?? "all categories"}'. Set category to '{named[0]}' (it starts a new search) or ask the user.");
        }

        var dropped = new List<string>();
        filters = DropInapplicable(filters, vocabulary, explicitlySet, dropped, errors);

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

        if (newTopic)
        {
            dropped.InsertRange(0, HardFields
                .Where(field => field != "category" && TextOf(state.Filters, field) is not null && TextOf(filters, field) is null && !dropped.Contains(field)));
            dropped.AddRange(state.Preferences.Keys.Where(key => !preferences.ContainsKey(key)).Select(key => $"preference.{key}"));
        }

        var preferencesChanged = preferences.Count != state.Preferences.Count
            || preferences.Any(pair => !state.Preferences.TryGetValue(pair.Key, out var value) || value != pair.Value);
        return new FilterPatchResult(filters, preferences, filters != state.Filters, preferencesChanged, resetApplied, [], dropped);
    }

    /// <summary>
    /// Categories the user names in the current message, matched against the catalog's own Hebrew category
    /// names (singular/plural and prefixes via LexicalMatcher). Negated mentions ("לא נעליים") do not count.
    /// </summary>
    public static IReadOnlyList<string> NamedCategories(string userMessage, CatalogVocabulary vocabulary)
    {
        if (vocabulary.CategoryNames is null)
        {
            return [];
        }
        var words = LexicalMatcher.AffirmedWords(userMessage);
        return vocabulary.CategoryNames
            .Where(pair => LexicalMatcher.ContentTerms(pair.Value) is { Count: > 0 } terms && terms.All(term => LexicalMatcher.ContainsTerm(words, term)))
            .Select(pair => pair.Key)
            .Order(StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>A different category with evidence, replacing an existing one, starts a new search topic.</summary>
    private static bool IsNewTopic(WorkingState state, IReadOnlyList<FilterChange> changes, string normalizedMessage)
    {
        if (state.Filters.Category is null || changes.Any(change => change.Op?.Trim().ToLowerInvariant() == FilterOperation.Reset))
        {
            return false;
        }
        var category = changes.FirstOrDefault(change => change.Field?.Trim() == "category" && change.Op?.Trim().ToLowerInvariant() == FilterOperation.Set);
        return category?.Value is { } value
            && !string.Equals(value.Trim(), state.Filters.Category, StringComparison.Ordinal)
            && HasEvidence(category.Evidence, normalizedMessage);
    }

    /// <summary>
    /// Data-driven compatibility: a size or audience that no active product of the selected category uses can
    /// only produce an empty result. Carried-over values are dropped and reported; a value the model set in
    /// this very message is rejected so that the agent asks instead of silently searching for nothing.
    /// </summary>
    private static SearchFilters DropInapplicable(SearchFilters filters, CatalogVocabulary vocabulary, HashSet<string> explicitlySet, List<string> dropped, List<string> errors)
    {
        if (filters.Category is null)
        {
            return filters;
        }

        if ((filters.Size ?? filters.SizeType ?? filters.SizeSystem) is not null
            && vocabulary.CategorySizes?.TryGetValue(filters.Category, out var sizes) == true
            && !sizes.Any(size => (filters.Size is null || size.Value == filters.Size)
                && (filters.SizeType is null || size.SizeType == filters.SizeType)
                && (filters.SizeSystem is null || size.SizeSystem == filters.SizeSystem)))
        {
            string[] sizeFields = ["size", "sizeType", "sizeSystem"];
            if (sizeFields.Any(explicitlySet.Contains))
            {
                errors.Add($"The requested size does not exist for category '{filters.Category}'.");
                return filters;
            }
            dropped.AddRange(sizeFields.Where(field => TextOf(filters, field) is not null));
            filters = filters with { Size = null, SizeType = null, SizeSystem = null };
        }

        if (filters.TargetAudience is { } audience
            && vocabulary.CategoryAudiences?.TryGetValue(filters.Category, out var audiences) == true
            && !audiences.Any(productAudience => CatalogVocabulary.AudienceIncludes(audience, productAudience)))
        {
            if (explicitlySet.Contains("targetAudience"))
            {
                errors.Add($"No products of category '{filters.Category}' exist for target audience '{audience}'.");
                return filters;
            }
            dropped.Add("targetAudience");
            filters = filters with { TargetAudience = null };
        }
        return filters;
    }

    private static string? TextOf(SearchFilters filters, string field) => field switch
    {
        "category" => filters.Category,
        "color" => filters.Color,
        "size" => filters.Size,
        "sizeType" => filters.SizeType,
        "sizeSystem" => filters.SizeSystem,
        "targetAudience" => filters.TargetAudience,
        "minPrice" => filters.MinPrice?.ToString(CultureInfo.InvariantCulture),
        "maxPrice" => filters.MaxPrice?.ToString(CultureInfo.InvariantCulture),
        _ => null
    };

    private static decimal? NumberOf(SearchFilters filters, string field) => field switch
    {
        "minPrice" => filters.MinPrice,
        "maxPrice" => filters.MaxPrice,
        _ => null
    };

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
