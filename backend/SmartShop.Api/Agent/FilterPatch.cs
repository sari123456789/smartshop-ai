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
    // רק לשדה category: הוספה/הסרה של סוגי מוצרים לקבוצה הקיימת ("תוסיפי גם מעילים", "בלי חולצות").
    public const string Add = "add";
    public const string Remove = "remove";
}

public sealed record FilterChange
{
    [Description("Hard filter: category, color, size, sizeType, sizeSystem, targetAudience, minPrice, maxPrice. Soft preference (ranking only, never filters): preference.style (e.g. elegant), preference.occasion (e.g. work, summer), preference.material (e.g. leather), preference.feature (e.g. comfortable for walking, lightweight). Write preference values in the user's own Hebrew words. Use 'all' only with op 'reset'.")]
    public required string Field { get; init; }

    [Description("One of: set, clear, keep, reset. For field 'category' also: add, remove.")]
    public required string Op { get; init; }

    [Description("New value for 'set'. Catalog slugs in English (e.g. white, shoes) or a number for prices. For category, 'all' means the whole catalog.")]
    public string? Value { get; init; }

    [Description("Only for field 'category' with set/add/remove: several category slugs, e.g. [\"shirts\",\"coats\",\"shoes\"]. Every listed category must be named in the evidence.")]
    public IReadOnlyList<string>? Values { get; init; }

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
    IReadOnlyDictionary<string, string>? CategoryNames = null,
    // שם הצבע בעברית (מטבלת Colors): לזיהוי כמה צבעים שונים באותה בקשה, שלא ניתנים לייצוג במסנן צבע יחיד.
    IReadOnlyDictionary<string, string>? ColorNames = null)
{
    public static readonly IReadOnlySet<string> TargetAudiences = new HashSet<string>(["women", "men", "unisex"]);

    public static async Task<CatalogVocabulary> LoadAsync(SmartShopDbContext db, CancellationToken cancellationToken)
    {
        var categoryNames = await db.Categories.AsNoTracking().ToDictionaryAsync(category => category.Slug, category => category.NameHe, cancellationToken);
        var categories = categoryNames.Keys.ToList();
        var colorNames = await db.Colors.AsNoTracking().ToDictionaryAsync(color => color.Slug, color => color.NameHe, cancellationToken);
        var colors = colorNames.Keys.ToList();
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
            categoryNames,
            colorNames);
    }

    /// <summary>Women and men also see unisex products.</summary>
    public static bool AudienceIncludes(string requested, string productAudience) =>
        requested == productAudience || (requested is "women" or "men" && productAudience == "unisex");
}

public sealed record FilterPatchResult(SearchFilters Filters, Dictionary<string, string> Preferences, bool FiltersChanged, bool PreferencesChanged, bool ResetApplied, IReadOnlyList<string> Errors, IReadOnlyList<string>? Dropped = null, string Intent = SearchIntents.Refine)
{
    public IReadOnlyList<string> DroppedFields => Dropped ?? [];
    // קודי סיבה קבועים (למשל evidence_missing) מתוך תחילית "[code]" של כל שגיאה - ללוג האבחון,
    // בלי הטקסט עצמו (שעלול להכיל ערכים שהמודל הציע מתוך מילות הלקוחה).
    public IReadOnlyList<string> ErrorCodes => Errors
        .Select(error => error.StartsWith('[') && error.IndexOf(']') > 1 ? error[1..error.IndexOf(']')] : "other")
        .ToArray();
    public bool IsValid => Errors.Count == 0;
}

/// <summary>
/// כוונות החיפוש (Search intent) - חלק מחוזה הכלי search_products.
/// המודל מצהיר מה הלקוחה רוצה לעשות עם החיפוש, ו-C# אוכף את המשמעות באופן דטרמיניסטי:
///   refine            - עדכון/צמצום: שדות שלא הוזכרו נשמרים (ברירת המחדל, כמו קודם).
///   new_search        - חיפוש חדש מאפס (גם באותה קטגוריה); רק שדות שנשמרו במפורש (keep) עוברים.
///   browse_all        - "כל ה...": רק היקף הקטגוריות נשאר; מסננים מצמצמים והעדפות מתנקים.
///                       ההיקף: הקטגוריות שנאמרו ("חולצות, מעילים ונעליים"), או כל הקטלוג ("תראי לי את כל הקטלוג").
///   clear_preferences - ניקוי כל ההעדפות הרכות בלבד; מסננים קשיחים נשמרים.
///   more              - "עוד": אותו חיפוש בדיוק, בלי שינויים, ומחריג מוצרים שכבר הוצגו.
///   reset             - ניקוי כל המסננים וההעדפות.
/// ניקוי שדה בודד ("לא משנה המחיר") נשאר clear רגיל בתוך refine.
/// </summary>
public static class SearchIntents
{
    public const string Refine = "refine";
    public const string NewSearch = "new_search";
    public const string BrowseAll = "browse_all";
    public const string ClearPreferences = "clear_preferences";
    public const string More = "more";
    public const string Reset = "reset";

    private static readonly HashSet<string> All = [Refine, NewSearch, BrowseAll, ClearPreferences, More, Reset];

    /// <summary>null/ריק = refine (תאימות לאחור). ערך לא מוכר = null (יידחה).</summary>
    public static string? Normalize(string? intent)
    {
        var value = intent?.Trim().ToLowerInvariant();
        return string.IsNullOrEmpty(value) ? Refine : All.Contains(value) ? value : null;
    }
}

/// <summary>
/// סימני כוונה בשפה (Intent cues): מילות שיח ודקדוק ("עוד", "כל", "בלי העדפות", "לאפס") - לא שמות מוצרים או קטגוריות.
/// משמשים לשני דברים:
///  1) לבדוק שהציטוט שהמודל צירף לכוונה באמת תומך בה (לא מספיק שהוא קיים בהודעה).
///  2) גיבוי דטרמיניסטי: אם המודל שלח refine אבל ההודעה מבקשת במפורש איפוס/ניקוי/הכל/עוד - C# מתקן.
/// שמות הקטגוריות לזיהוי "כל ה{קטגוריה}" נלקחים מטבלת Categories (דרך NamedCategories), לא מהקוד.
/// </summary>
public static class IntentCues
{
    // ביטויים מפורשים להתחלה מאפס (הרשימה הקיימת + "תשכח").
    public static readonly string[] ResetPhrases = ["חיפוש חדש", "מההתחלה", "מחדש", "לאפס", "אפס", "נקה הכל", "נקי הכל", "תשכח", "new search", "start over"];
    private static readonly string[] MoreWords = ["עוד", "נוספים", "נוספות", "נוסף", "נוספת", "אחרים", "אחרות", "המשך", "more"];
    private static readonly string[] PreferenceWords = ["העדפה", "העדפות"];
    private static readonly string[] RemovalWords = ["בלי", "ללא", "לנקות", "נקה", "נקי", "להסיר", "הסר", "הסירי", "תתעלם", "להתעלם", "להתחשב", "לבטל", "בטל"];
    private const string AllWord = "כל";
    // ביטויים מפורשים לחיפוש בכל הקטלוג (שיח, לא שמות מוצרים). נבדקים בחיוב בלבד, כמו איפוס.
    public static readonly string[] AllCatalogPhrases = ["כל הקטלוג", "בכל הקטלוג", "כל המוצרים", "כל החנות", "בכל החנות", "כל מה שיש"];

    /// <summary>בקשה מפורשת לכל הקטלוג ("כל המוצרים השחורים עד 200"), לא בשלילה.</summary>
    public static bool IsAllCatalog(string text)
    {
        var affirmed = " " + string.Join(' ', LexicalMatcher.AffirmedWords(text ?? "")) + " ";
        return AllCatalogPhrases.Any(phrase => affirmed.Contains(" " + string.Join(' ', LexicalMatcher.Words(phrase)), StringComparison.Ordinal));
    }

    /// <summary>
    /// בקשת איפוס מפורשת - רק כשהביטוי נאמר בחיוב. נבדק על המילים שאינן בטווח שלילה (AffirmedWords),
    /// כך ש"לא רוצה להתחיל חיפוש חדש" אינו איפוס, אבל "בואי נתחיל חיפוש חדש" כן.
    /// ההתאמה היא תת-מחרוזת על המילים המנורמלות ("תאפס" מכיל "אפס"), כמו קודם.
    /// </summary>
    public static bool IsReset(string text)
    {
        var affirmed = " " + string.Join(' ', LexicalMatcher.AffirmedWords(text ?? "")) + " ";
        return ResetPhrases.Any(phrase => affirmed.Contains(string.Join(' ', LexicalMatcher.Words(phrase)), StringComparison.Ordinal));
    }

    public static bool IsMore(string text) => HasWord(text, MoreWords);

    // "בלי העדפות", "בלי להתחשב בהעדפות": גם מילה של "העדפה" וגם מילת הסרה. הבדיקה על המילים הגולמיות
    // (Words ולא AffirmedWords), כי כאן מילת השלילה "בלי" היא בדיוק הבקשה.
    public static bool IsClearPreferences(string text) => HasWord(text, PreferenceWords) && HasWord(text, RemovalWords);

    /// <summary>
    /// היקף "עיון" (browse) שההודעה מבקשת, או null:
    ///   - "כל ה{קטגוריה}" / הודעה שכל מילות התוכן שלה הן שמות קטגוריות ("נעליים", "חולצות, מעילים ונעליים") - הקטגוריות האלה;
    ///   - "תראי לי את כל הקטלוג" (בלי קטגוריה) - כל הקטלוג.
    /// "נעליים בשחור" -> null (יש תכונה, זה צמצום רגיל).
    /// </summary>
    public static SearchFilters? BrowseScope(string text, CatalogVocabulary vocabulary)
    {
        var named = FilterPatcher.NamedCategories(text, vocabulary);
        if (named.Count == 0)
        {
            return IsAllCatalog(text) && !FilterPatcher.HasAttributeWords(text, vocabulary) ? new SearchFilters { AllCategories = true } : null;
        }
        if (vocabulary.CategoryNames is null)
        {
            return null;
        }
        var categoryTerms = named.SelectMany(slug => LexicalMatcher.ContentTerms(vocabulary.CategoryNames[slug])).ToArray();
        var words = LexicalMatcher.Words(text);
        // "כל" שמיד אחריו מילה של שם קטגוריה.
        var allBeforeCategory = words.Select((word, index) => (word, index)).Any(item =>
            item.word == AllWord && item.index + 1 < words.Count && categoryTerms.Any(term => LexicalMatcher.WordsMatch(words[item.index + 1], term)));
        // אין אף מילת תוכן מלבד שמות הקטגוריות ("נעליים", "רק נעליים בבקשה", "חולצות, מעילים ונעליים").
        var categoryOnly = LexicalMatcher.ContentTerms(text).All(term =>
            term == AllWord || categoryTerms.Any(categoryTerm => LexicalMatcher.WordsMatch(term, categoryTerm)));
        return allBeforeCategory || categoryOnly ? new SearchFilters { Categories = named } : null;
    }

    /// <summary>תאימות: קטגוריה יחידה של עיון ("כל החצאיות" -> skirts), או null.</summary>
    public static string? BrowseCategory(string text, CatalogVocabulary vocabulary) =>
        BrowseScope(text, vocabulary) is { Categories: [var single] } ? single : null;

    /// <summary>האם הציטוט שהמודל צירף תומך בכוונה שהוא הצהיר עליה.</summary>
    public static bool Supports(string intent, string evidence, CatalogVocabulary vocabulary) => intent switch
    {
        SearchIntents.Reset => IsReset(evidence),
        SearchIntents.More => IsMore(evidence),
        SearchIntents.ClearPreferences => IsClearPreferences(evidence),
        SearchIntents.BrowseAll => BrowseScope(evidence, vocabulary) is not null || IsAllCatalog(evidence),
        // חיפוש חדש: הציטוט מזכיר סוג מוצר מהקטלוג, או ביטוי התחלה מחדש.
        SearchIntents.NewSearch => FilterPatcher.NamedCategories(evidence, vocabulary).Count > 0 || IsReset(evidence),
        _ => true
    };

    /// <summary>
    /// גיבוי דטרמיניסטי כשהמודל שלח refine: לפי ההודעה עצמה. סדר העדיפות: איפוס, הכל, ניקוי העדפות, עוד.
    /// "עוד" רק כשאין שינויים אמיתיים (אחרת "עוד משהו אלגנטי" הוא צמצום, לא עמוד הבא).
    /// </summary>
    public static string Detect(string message, CatalogVocabulary vocabulary, IReadOnlyList<FilterChange> changes)
    {
        if (IsReset(message))
        {
            return SearchIntents.Reset;
        }
        if (BrowseScope(message, vocabulary) is not null)
        {
            return SearchIntents.BrowseAll;
        }
        if (IsClearPreferences(message))
        {
            return SearchIntents.ClearPreferences;
        }
        var hasRealChanges = changes.Any(change => change.Op?.Trim().ToLowerInvariant() != FilterOperation.Keep);
        return IsMore(message) && !hasRealChanges ? SearchIntents.More : SearchIntents.Refine;
    }

    private static bool HasWord(string text, IReadOnlyList<string> cues)
    {
        var words = LexicalMatcher.Words(text);
        // LexicalMatcher מסיר אות תחילית אחת; כאן מאפשרים גם תחילית כפולה עם ה' ("מההעדפות", "שהעדפות" כבר מכוסה).
        return words.Any(word => cues.Any(cue => LexicalMatcher.WordsMatch(word, cue)
            || (word.Length >= 5 && word[1] == 'ה' && "משלבוכ".Contains(word[0]) && LexicalMatcher.WordsMatch(word[1..], cue))));
    }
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

    /// <param name="intent">הכוונה שהמודל הצהיר (null = refine).</param>
    /// <param name="intentEvidence">ציטוט מההודעה שתומך בכוונה (חובה לכל כוונה שאינה refine).</param>
    public static FilterPatchResult Apply(WorkingState state, IReadOnlyList<FilterChange>? changes, string userMessage, CatalogVocabulary vocabulary,
        string? intent = null, string? intentEvidence = null)
    {
        var errors = new List<string>();
        var filters = state.Filters;
        var preferences = new Dictionary<string, string>(state.Preferences);
        var resetApplied = false;
        changes ??= [];

        if (changes.Count > MaxChanges)
        {
            return Fail(state, $"[too_many_changes] At most {MaxChanges} changes are allowed.");
        }

        var duplicates = changes.GroupBy(change => change.Field, StringComparer.Ordinal).Where(group => group.Count() > 1).Select(group => group.Key).ToArray();
        if (duplicates.Length > 0)
        {
            return Fail(state, $"[duplicate_field] Each field may appear once: {string.Join(", ", duplicates)}.");
        }

        var normalizedMessage = Normalize(userMessage);

        // ---- שלב הכוונה (Intent) ----
        // 1) כוונה לא מוכרת נדחית. 2) כוונה שאינה refine חייבת ציטוט שקיים בהודעה *ושתומך בכוונה*
        //    (למשל reset עם הציטוט "חצאית" נדחה). 3) כשהמודל שלח refine - גיבוי דטרמיניסטי לפי ההודעה עצמה,
        //    כדי שבקשת איפוס/ניקוי מפורשת תכובד גם כשהמודל "שוכח" (באג שנמצא בפרודקשן).
        var requested = SearchIntents.Normalize(intent);
        if (requested is null)
        {
            return Fail(state, $"[unknown_intent] intent must be one of refine, new_search, browse_all, clear_preferences, more, reset.");
        }
        if (requested != SearchIntents.Refine)
        {
            if (!HasEvidence(intentEvidence, normalizedMessage))
            {
                return Fail(state, $"[intent_evidence_missing] intent '{requested}' requires intentEvidence copied from the current user message.");
            }
            if (!IntentCues.Supports(requested, intentEvidence!, vocabulary))
            {
                return Fail(state, $"[intent_not_supported] The intentEvidence does not express '{requested}'. Use refine, or ask the user.");
            }
        }
        var resolved = requested == SearchIntents.Refine ? IntentCues.Detect(userMessage, vocabulary, changes) : requested;
        if (resolved == SearchIntents.More && changes.Any(change => change.Op?.Trim().ToLowerInvariant() != FilterOperation.Keep))
        {
            // "עוד" = אותו חיפוש בדיוק. שינוי מסננים יחד עם "עוד" סותר את עצמו.
            return Fail(state, "[more_with_changes] intent 'more' repeats the same search; send no filter changes with it.");
        }

        // מצב ההתחלה לפי הכוונה. newTopic (החלפת קטגוריה בתוך refine) נשאר כמו קודם.
        var newTopic = resolved == SearchIntents.Refine && IsNewTopic(state, changes, normalizedMessage);
        var startsOver = newTopic || resolved is SearchIntents.NewSearch or SearchIntents.BrowseAll or SearchIntents.Reset;
        if (startsOver)
        {
            filters = new SearchFilters();
            preferences.Clear();
            // בחיפוש מאפס, ההיקף נלקח מההודעה עצמה (גם כשהמודל לא שלח set): הקטגוריות שנאמרו בחיוב, או "כל הקטלוג".
            // ב-browse_all בלי היקף בהודעה - ההיקף הנוכחי נשמר. ב-new_search אחרי שינוי נושא, ה-set של המודל קובע.
            var namedNow = NamedCategories(userMessage, vocabulary);
            var startScope = namedNow.Count > 0 ? new SearchFilters { Categories = namedNow }
                : IsAllCatalogRequest(userMessage, intentEvidence) ? new SearchFilters { AllCategories = true }
                : resolved == SearchIntents.BrowseAll ? new SearchFilters { Categories = state.Filters.Categories, AllCategories = state.Filters.AllCategories }
                : null;
            if (!newTopic && startScope is not null)
            {
                filters = filters with { Categories = startScope.Categories, AllCategories = startScope.AllCategories };
            }
        }
        if (resolved == SearchIntents.ClearPreferences)
        {
            preferences.Clear();
        }
        if (resolved == SearchIntents.Reset)
        {
            resetApplied = true;
        }
        var explicitlySet = new HashSet<string>(StringComparer.Ordinal);

        foreach (var change in changes.OrderBy(change => change.Op == FilterOperation.Reset ? 0 : 1))
        {
            var op = change.Op?.Trim().ToLowerInvariant();
            var field = change.Field?.Trim() ?? "";

            if (op == FilterOperation.Keep)
            {
                // Within a topic nothing changes; across a topic change, an evidenced keep carries the old value over.
                if (startsOver && resolved != SearchIntents.Reset && HasEvidence(change.Evidence, normalizedMessage))
                {
                    if (field == "category")
                    {
                        // keep של קטגוריה מעביר את כל ההיקף (קבוצת קטגוריות או כל הקטלוג), לא רק ערך יחיד.
                        filters = filters with { Categories = state.Filters.Categories, AllCategories = state.Filters.AllCategories };
                    }
                    else if (HardFields.Contains(field))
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
            if (op is FilterOperation.Add or FilterOperation.Remove && field != "category")
            {
                errors.Add($"[unknown_op] '{op}' is only valid for field 'category'.");
                continue;
            }
            if (op is not (FilterOperation.Set or FilterOperation.Clear or FilterOperation.Reset or FilterOperation.Add or FilterOperation.Remove))
            {
                errors.Add($"[unknown_op] Unknown op '{change.Op}' for field '{field}'.");
                continue;
            }
            if (!HasEvidence(change.Evidence, normalizedMessage))
            {
                errors.Add($"[evidence_missing] '{op}' on '{field}' requires evidence copied from the current user message.");
                continue;
            }

            if (op == FilterOperation.Reset)
            {
                if (field != "all")
                {
                    errors.Add("[reset_field] reset must use field 'all'.");
                }
                else if (!state.ResetAuthorizedByUser && !IntentCues.IsReset(change.Evidence!))
                {
                    errors.Add("[reset_not_requested] reset requires an explicit new-search request from the user.");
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
                    errors.Add($"[invalid_value] '{field}' needs a value of at most 100 characters.");
                }
                else
                {
                    preferences[key] = change.Value.Trim();
                }
                continue;
            }

            if (!HardFields.Contains(field))
            {
                errors.Add($"[unknown_field] Unknown field '{field}'.");
                continue;
            }

            if (field == "category" && op is FilterOperation.Set or FilterOperation.Add or FilterOperation.Remove)
            {
                var categoryError = ApplyCategoryChange(change, op!, filters, vocabulary, out var scoped);
                if (categoryError is not null)
                {
                    errors.Add(categoryError);
                    continue;
                }
                filters = scoped;
                explicitlySet.Add(field);
                continue;
            }

            if (op == FilterOperation.Clear)
            {
                filters = With(filters, field, null, null);
                continue;
            }

            var error = ValidateValue(field, change.Value, change.Evidence!, vocabulary, out var text, out var number);
            // קטגוריה חייבת להופיע בראיה עצמה, בחיוב: "נעליים" מצדיק shoes, אבל "תראי לי הכל" או "לא נעליים" לא.
            // (נמצא בפרודקשן: בבקשה "כל הקטלוג" המודל שלח category=shoes עם ציטוט שלא מזכיר נעליים, והבקשה התקבלה.)
            // השמות מטבלת Categories (NamedCategories, מודע לשלילה); בלי שמות בקטלוג - הבדיקה לא חלה.
            if (error is null && field == "category" && vocabulary.CategoryNames is not null
                && !NamedCategories(change.Evidence!, vocabulary).Contains(text!))
            {
                errors.Add($"[category_not_in_evidence] The evidence for category '{text}' must name that product type in the user's words.");
                continue;
            }
            if (error is not null)
            {
                // קטגוריה שאינה בקטלוג מקבלת קוד נפרד: המודל צריך לדעת שהחנות לא מוכרת את סוג המוצר הזה,
                // ולא "לתקן" שוב ושוב את אותו ערך.
                errors.Add(field == "category" ? $"[unknown_category] {error}" : $"[invalid_value] {error}");
                continue;
            }
            filters = With(filters, field, text, number);
            explicitlySet.Add(field);
        }

        // Deterministic guard: the categories the user asks for must be in the searched scope - לא משמיטים בשקט סוג מוצר.
        // אילו קטגוריות "מבוקשות"? אזכור לבדו אינו כוונת חיפוש ("תיק שמתאים לנעליים", "מה ההבדל בין חצאיות לנעליים?"), ולכן:
        //   - קטגוריה יחידה שנאמרת בחיוב (כמו קודם);
        //   - קטגוריות שנאמרות כרשימה רצופה ("חולצות, מעילים ונעליים", "נעליים וחולצות") - כולן.
        // שלילה ("בלי חולצות") אינה בקשה.
        var named = NamedCategories(userMessage, vocabulary);
        var requestedCategories = named.Count == 1 ? named : ListedCategories(userMessage, vocabulary);
        var omitted = requestedCategories.Where(slug => !filters.HasScope || !filters.IncludesCategory(slug)).ToArray();
        if (errors.Count == 0 && omitted.Length > 0)
        {
            errors.Add(omitted.Length == 1 && requestedCategories.Count == 1
                ? $"[category_mismatch] The current message names the category '{omitted[0]}', but the resulting filters search " +
                  $"'{Describe(filters)}'. Set category to '{omitted[0]}' (it starts a new search) or ask the user."
                : $"[category_mismatch] The current message asks for {string.Join(", ", omitted.Select(slug => $"'{slug}'"))}, but the resulting " +
                  $"search scope is '{Describe(filters)}'. Include every requested category (set with values, or add), or ask the user.");
        }
        // דרישות שאינן ניתנות לייצוג במסננים משותפים ("נעליים לבנות ... וחולצה שחורה"): לא ממזגים בשקט.
        if (errors.Count == 0 && ConflictingRequirement(userMessage, filters, vocabulary) is { } conflict)
        {
            errors.Add($"[conflicting_requirements] {conflict} Shared filters apply to every selected category; explain this to the user " +
                "or ask which requirement to use.");
        }

        var dropped = new List<string>();
        filters = DropInapplicable(filters, vocabulary, explicitlySet, dropped, errors);

        if (filters.MinPrice.HasValue && filters.MaxPrice.HasValue && filters.MinPrice > filters.MaxPrice)
        {
            errors.Add("[price_range] minPrice must be less than or equal to maxPrice.");
        }
        if (filters.Size is not null && !vocabulary.Sizes.Any(size =>
                size.Value == filters.Size
                && (filters.SizeType is null || size.SizeType == filters.SizeType)
                && (filters.SizeSystem is null || size.SizeSystem == filters.SizeSystem)))
        {
            errors.Add("[size_invalid] The size, sizeType and sizeSystem combination does not exist in the catalog.");
        }

        if (errors.Count > 0)
        {
            return Fail(state, [.. errors]);
        }

        if (preferences.Count > MaxPreferences)
        {
            return Fail(state, $"[too_many_preferences] At most {MaxPreferences} soft preferences are allowed.");
        }

        if (startsOver || resolved == SearchIntents.ClearPreferences)
        {
            dropped.InsertRange(0, HardFields
                .Where(field => field != "category" && TextOf(state.Filters, field) is not null && TextOf(filters, field) is null && !dropped.Contains(field)));
            dropped.AddRange(state.Preferences.Keys.Where(key => !preferences.ContainsKey(key)).Select(key => $"preference.{key}"));
        }

        var preferencesChanged = preferences.Count != state.Preferences.Count
            || preferences.Any(pair => !state.Preferences.TryGetValue(pair.Key, out var value) || value != pair.Value);
        return new FilterPatchResult(filters, preferences, filters != state.Filters, preferencesChanged, resetApplied, [], dropped, resolved);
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

    /// <summary>
    /// "set" של קטגוריות שאין להן אף חפיפה עם ההיקף הנוכחי (נעליים -> חצאיות) הוא נושא חדש: שאר המסננים וההעדפות מתנקים.
    /// חפיפה ("בעצם רק נעליים" מתוך נעליים+חולצות), add ו-remove - הם צמצום/הרחבה של אותו חיפוש.
    /// </summary>
    private static bool IsNewTopic(WorkingState state, IReadOnlyList<FilterChange> changes, string normalizedMessage)
    {
        if (state.Filters.Categories is null || state.Filters.AllCategories
            || changes.Any(change => change.Op?.Trim().ToLowerInvariant() == FilterOperation.Reset))
        {
            return false;
        }
        var category = changes.FirstOrDefault(change => change.Field?.Trim() == "category" && change.Op?.Trim().ToLowerInvariant() == FilterOperation.Set);
        if (category is null || !HasEvidence(category.Evidence, normalizedMessage))
        {
            return false;
        }
        var requested = CategoryValues(category);
        return requested.Count > 0 && !requested.Contains("all") && !requested.Intersect(state.Filters.Categories).Any();
    }

    private static IReadOnlyList<string> CategoryValues(FilterChange change) =>
        (change.Values ?? []).Append(change.Value).Where(value => !string.IsNullOrWhiteSpace(value)).Select(value => value!.Trim()).Distinct().ToArray();

    /// <summary>
    /// שינוי בהיקף הקטגוריות. לכל קטגוריה נבדקת ראיה משלה:
    ///   set/add - הקטגוריה נאמרת בחיוב בציטוט (NamedCategories); "all" - ביטוי מפורש לכל הקטלוג;
    ///   remove  - הקטגוריה מוזכרת בציטוט (גם בשלילה, כי "בלי חולצות" הוא בדיוק ההסרה).
    /// </summary>
    private static string? ApplyCategoryChange(FilterChange change, string op, SearchFilters current, CatalogVocabulary vocabulary, out SearchFilters result)
    {
        result = current;
        var values = CategoryValues(change);
        if (values.Count == 0)
        {
            return $"[invalid_value] '{op}' on 'category' requires a value.";
        }
        if (values.Contains("all"))
        {
            if (op != FilterOperation.Set || values.Count > 1)
            {
                return "[invalid_value] 'all' is only valid alone, with op 'set'.";
            }
            if (!IntentCues.IsAllCatalog(change.Evidence!))
            {
                return "[category_not_in_evidence] category 'all' requires the user to ask explicitly for the whole catalog.";
            }
            result = current with { Categories = null, AllCategories = true };
            return null;
        }
        var unknown = values.Where(value => !vocabulary.Categories.Contains(value)).ToArray();
        if (unknown.Length > 0)
        {
            return $"[unknown_category] {string.Join(", ", unknown.Select(value => $"'{value}'"))} is not a catalog category. " +
                $"Allowed: {string.Join(", ", vocabulary.Categories.Order())}.";
        }
        if (vocabulary.CategoryNames is not null)
        {
            var evidenced = op == FilterOperation.Remove ? MentionedCategories(change.Evidence!, vocabulary) : NamedCategories(change.Evidence!, vocabulary);
            var missing = values.Where(value => !evidenced.Contains(value)).ToArray();
            if (missing.Length > 0)
            {
                return $"[category_not_in_evidence] The evidence must name {string.Join(", ", missing.Select(value => $"'{value}'"))} in the user's words.";
            }
        }
        if (op == FilterOperation.Remove && current.AllCategories)
        {
            return "[unsupported_exclusion] Excluding a category from the whole catalog is not supported; set the wanted categories instead.";
        }
        result = op switch
        {
            FilterOperation.Set => current with { Categories = values, AllCategories = false },
            FilterOperation.Add => current.AllCategories ? current : current with { Categories = (current.Categories ?? []).Concat(values).ToArray() },
            _ => current with { Categories = (current.Categories ?? []).Except(values).ToArray() }
        };
        return null;
    }

    /// <summary>
    /// קטגוריות שנאמרות כרשימה: שתי מילים צמודות או יותר שכל אחת היא שם קטגוריה, מחוברות בפסיק או ב-ו' החיבור
    /// ("חולצות, מעילים ונעליים", "נעליים וחולצות לבנות"). "תיק שמתאים לנעליים" או "בין חצאיות לנעליים" אינם רשימה.
    /// מחזיר רק קטגוריות שנאמרות בחיוב.
    /// </summary>
    public static IReadOnlyList<string> ListedCategories(string text, CatalogVocabulary vocabulary)
    {
        if (vocabulary.CategoryNames is null)
        {
            return [];
        }
        var affirmed = NamedCategories(text, vocabulary);
        var tokens = (text ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        string? CategoryOf(string token) => vocabulary.CategoryNames
            .Where(pair => LexicalMatcher.ContentTerms(pair.Value) is [var term] && LexicalMatcher.Words(token) is [var word] && LexicalMatcher.WordsMatch(word, term))
            .Select(pair => pair.Key).FirstOrDefault();
        var listed = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index + 1 < tokens.Length; index++)
        {
            var left = CategoryOf(tokens[index]);
            if (left is null)
            {
                continue;
            }
            // שכן ישיר ("נעליים, חולצות" / "נעליים וחולצות"), או דרך מילת חיבור אחת ("נעליים וגם חולצות").
            var next = index + 1;
            var connector = ListConnectors.Contains(tokens[next].TrimEnd(','));
            if (connector && next + 1 < tokens.Length)
            {
                next++;
            }
            var right = CategoryOf(tokens[next]);
            var joined = connector || tokens[index].EndsWith(',') || tokens[next].StartsWith('ו');
            if (right is not null && right != left && joined)
            {
                listed.Add(left);
                listed.Add(right);
            }
        }
        return listed.Where(affirmed.Contains).Order(StringComparer.Ordinal).ToArray();
    }

    // מילות חיבור של רשימה בין שני סוגי מוצרים.
    private static readonly HashSet<string> ListConnectors = new(["וגם", "גם", "וכן"], StringComparer.Ordinal);

    /// <summary>קטגוריות שמוזכרות בטקסט בכל צורה, כולל בשלילה ("בלי חולצות") - להסרה בלבד.</summary>
    public static IReadOnlyList<string> MentionedCategories(string text, CatalogVocabulary vocabulary)
    {
        if (vocabulary.CategoryNames is null)
        {
            return [];
        }
        var words = LexicalMatcher.Words(text);
        return vocabulary.CategoryNames
            .Where(pair => LexicalMatcher.ContentTerms(pair.Value) is { Count: > 0 } terms && terms.All(term => LexicalMatcher.ContainsTerm(words, term)))
            .Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray();
    }

    private static bool IsAllCatalogRequest(string userMessage, string? intentEvidence) =>
        IntentCues.IsAllCatalog(userMessage) || (intentEvidence is not null && IntentCues.IsAllCatalog(intentEvidence));

    /// <summary>האם בטקסט יש מילות תכונה (צבע מהקטלוג או מספר) - כדי ש"כל המוצרים השחורים" לא ייחשב לעיון בלבד.</summary>
    public static bool HasAttributeWords(string text, CatalogVocabulary vocabulary) =>
        Digits().IsMatch(text) || NamedColors(text, vocabulary).Count > 0;

    /// <summary>צבעים מהקטלוג (שמות עבריים מטבלת Colors) שנאמרים בחיוב בטקסט.</summary>
    public static IReadOnlyList<string> NamedColors(string text, CatalogVocabulary vocabulary)
    {
        if (vocabulary.ColorNames is null)
        {
            return [];
        }
        var words = LexicalMatcher.AffirmedWords(text);
        return vocabulary.ColorNames
            .Where(pair => LexicalMatcher.ContentTerms(pair.Value) is { Count: > 0 } terms && terms.All(term => LexicalMatcher.ContainsTerm(words, term)))
            .Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// דרישות שונות שאי אפשר לייצג במסנן משותף יחיד: שני צבעים שונים בחיוב, או שני גבולות מחיר עליונים שונים.
    /// דוגמה: "נעליים לבנות עד 300 וחולצה שחורה עד 150". היוריסטיקה דטרמיניסטית - לא מבינה כל ניסוח.
    /// </summary>
    private static string? ConflictingRequirement(string userMessage, SearchFilters filters, CatalogVocabulary vocabulary)
    {
        var colors = NamedColors(userMessage, vocabulary);
        if (colors.Count > 1 && filters.Color is not null)
        {
            return $"The message asks for several colors ({string.Join(", ", colors)}) but only one color filter exists.";
        }
        var limits = UpperLimits().Matches(userMessage).Select(match => match.Groups[1].Value).Distinct().ToArray();
        if (limits.Length > 1 && filters.MaxPrice is not null)
        {
            return $"The message gives several different price limits ({string.Join(", ", limits)}) but only one maxPrice exists.";
        }
        return null;
    }

    private static string Describe(SearchFilters filters) =>
        filters.AllCategories ? "all categories" : filters.Categories is { } categories ? string.Join(",", categories) : "no category";

    /// <summary>
    /// Data-driven compatibility: a size or audience that no active product of the selected category uses can
    /// only produce an empty result. Carried-over values are dropped and reported; a value the model set in
    /// this very message is rejected so that the agent asks instead of silently searching for nothing.
    /// </summary>
    private static SearchFilters DropInapplicable(SearchFilters filters, CatalogVocabulary vocabulary, HashSet<string> explicitlySet, List<string> dropped, List<string> errors)
    {
        if (!filters.HasScope)
        {
            return filters;
        }
        // הקטגוריות שבהיקף (בכל הקטלוג - כולן). מסנן משותף חייב להיות הגיוני לכל אחת מהן.
        var scope = filters.AllCategories ? vocabulary.Categories.Order(StringComparer.Ordinal).ToArray() : filters.Categories!;

        // מידה: חייבת להתקיים בכל הקטגוריות שבהיקף (38 לנעליים אינה מידה של חולצות). מידה שאינה משותפת לא "נמחקת" בשקט
        // כשהלקוחה ביקשה אותה עכשיו - נדחית, כדי שהמודל יסביר או ישאל.
        var sizeless = (filters.Size ?? filters.SizeType ?? filters.SizeSystem) is null ? [] : scope
            .Where(category => vocabulary.CategorySizes?.TryGetValue(category, out var sizes) == true
                && !sizes.Any(size => (filters.Size is null || size.Value == filters.Size)
                    && (filters.SizeType is null || size.SizeType == filters.SizeType)
                    && (filters.SizeSystem is null || size.SizeSystem == filters.SizeSystem)))
            .ToArray();
        if (sizeless.Length > 0)
        {
            string[] sizeFields = ["size", "sizeType", "sizeSystem"];
            if (sizeFields.Any(explicitlySet.Contains))
            {
                errors.Add(scope.Count == 1
                    ? $"[category_incompatible] The requested size does not exist for category '{scope[0]}'."
                    : $"[size_not_shared] The requested size does not exist for {string.Join(", ", sizeless)}; a shared size filter applies to every selected category.");
                return filters;
            }
            dropped.AddRange(sizeFields.Where(field => TextOf(filters, field) is not null));
            filters = filters with { Size = null, SizeType = null, SizeSystem = null };
        }

        // קהל יעד: מספיק שקטגוריה אחת לפחות בהיקף כוללת אותו (בשאר פשוט לא יהיו תוצאות).
        if (filters.TargetAudience is { } audience
            && scope.All(category => vocabulary.CategoryAudiences?.TryGetValue(category, out var audiences) == true
                && !audiences.Any(productAudience => CatalogVocabulary.AudienceIncludes(audience, productAudience))))
        {
            if (explicitlySet.Contains("targetAudience"))
            {
                errors.Add($"[category_incompatible] No products of {string.Join(", ", scope)} exist for target audience '{audience}'.");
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

    // גבול מחיר עליון בהודעה: "עד 300", "מתחת ל-150", "פחות מ 200".
    [GeneratedRegex(@"(?:עד|מתחת\s*ל-?|פחות\s*מ-?)\s*(\d+)")]
    private static partial Regex UpperLimits();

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
        "category" => filters with { Categories = text is null ? null : [text], AllCategories = false },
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
