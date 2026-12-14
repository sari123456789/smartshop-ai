using System.Text.RegularExpressions;
using SmartShop.Api.Agent;
using SmartShop.Api.Semantic;

namespace SmartShop.Api.Chat;

/// <summary>מוצר מהקטלוג כפי שהשומר רואה אותו: שם וטקסט (לזיהוי שמות ותכונות שלא הוצגו).</summary>
public sealed record CatalogText(string Name, string Description, IReadOnlyList<string> Tags);

/// <summary>
/// העובדות המאומתות של התור, אחרי FinalResponseValidator. השומר משווה אליהן את הטקסט של המודל.
/// </summary>
public sealed record MessageFacts(
    string ResponseType,
    IReadOnlyList<ProductCard> Shown,
    IReadOnlyDictionary<string, string> Preferences,
    SearchFilters Filters,
    string UserMessage,
    IReadOnlyList<CatalogText> Catalog,
    // דרגת התאמה של מוצר כלשהו ירדה בין החיפוש לאימות הסופי (הטקסט נכתב לפי הדרגה הישנה).
    bool GradeDowngraded = false,
    // חלק מהמוצרים שהמודל בחר נפלו באימות (אזל, מחיר השתנה) - הטקסט עלול לתאר מוצרים שלא מוצגים.
    bool ResultsChanged = false,
    // ערכי מידה שקיימים בקטלוג: מותר להזכיר אותם בשאלת הבהרה ("38 או 39?").
    IReadOnlySet<string>? SizeValues = null);

public sealed record GuardResult(bool Accepted, string? Reason)
{
    public static readonly GuardResult Ok = new(true, null);
    public static GuardResult Reject(string reason) => new(false, reason);
}

/// <summary>
/// קודי סיבה קבועים לשימוש ב-Fallback (נרשמים בלוג ובתגובה; לעולם לא הטקסט עצמו).
/// </summary>
public static class GuardReasons
{
    public const string Empty = "empty";
    public const string TooLong = "too_long";
    public const string Markup = "markup_or_link";
    public const string NumberInProductReply = "number_or_price";
    public const string UnknownNumber = "unknown_number";
    public const string UnshownProduct = "unshown_product";
    public const string UnknownName = "unknown_name";
    public const string ContradictsResults = "contradicts_results";
    public const string UnsupportedPreferenceClaim = "unsupported_preference_claim";
    public const string UnsupportedAttribute = "unsupported_attribute";
    public const string UnsupportedPromise = "unsupported_promise";
    public const string GradeDowngraded = "grade_downgraded";
    public const string ResultsChanged = "results_changed";
    // ה-AI service החליף או הסיר מזהים לא מורשים: הטקסט של המודל נכתב על מוצרים אחרים, ולכן לא מוצג.
    public const string IdsRecovered = "ids_recovered";
}

/// <summary>
/// שומר ההודעה (MessageGuard): מחליט אם להציג את הניסוח החופשי של Gemini או ניסוח Fallback בטוח.
///
/// חשוב להבין מה הוא *לא*: הוא אינו מוכיח שכל טענה בטקסט חופשי נכונה. אלה היוריסטיקות (Heuristics) -
/// בדיקות מילוליות שמזהות סוגי סתירות ידועים בין הטקסט לבין העובדות המאומתות. טענה שמנוסחת במילים
/// שהבדיקות לא מכירות יכולה לעבור. לכן ההגנה העיקרית היא מבנית:
///   - העובדות (מוצרים, מחירים, מלאי, דרגת התאמה, "X מתוך Y") מוצגות בממשק מתוך נתוני C#, לא מתוך הטקסט.
///   - הטקסט לא משפיע על נתוני המוצרים, על מצב השיחה או על הפעלת כלים - הוא רק מוצג (כטקסט, בלי HTML).
/// השומר רק מוריד את הסיכון שהטקסט יסתור את מה שמוצג לידו.
///
/// הכללים מותאמים לסוג התשובה: למשל בתשובת המלצות אסור מספר (המחירים בכרטיסים), אבל בשאלת הבהרה
/// מותר מספר שהלקוחה עצמה אמרה או שקיים במסננים ("38 או 39?").
/// </summary>
public static partial class MessageGuard
{
    public const int MaxChars = 400;

    // סוגים שמציגים מוצרים: הטקסט נשען על כרטיסים, ולכן כללים מחמירים יותר.
    private static readonly HashSet<string> ProductTypes =
        [ResponseTypes.Recommendations, ResponseTypes.Alternatives, ResponseTypes.ProductDetails, ResponseTypes.Availability];

    // היוריסטיקה: מילים שמבטאות הסתייגות ("אין לי מספיק מידע", "לא בטוח"). מאפשרות להזכיר העדפה שלא אומתה.
    private static readonly string[] HedgeWords = ["מידע", "בטוח", "בטוחה", "אומת", "אומתו", "ברור", "לוודא", "מופיע", "מופיעה", "מציין", "כתוב"];

    // היוריסטיקה: הבטחות איכות וסופרלטיבים שאין להם בסיס בנתוני הקטלוג. נבדקות רק בתשובות עם מוצרים.
    private static readonly string[] PromiseWords = ["הכי", "מושלם", "מושלמת", "מושלמים", "מושלמות", "איכותי", "איכותית", "איכותיים", "איכותיות",
        "מבטיח", "מבטיחה", "מובטח", "מובטחת", "בוודאות", "ספק", "אחריות"];

    public static GuardResult Check(string? message, MessageFacts facts)
    {
        var text = message?.Trim() ?? "";
        if (text.Length == 0)
        {
            return GuardResult.Reject(GuardReasons.Empty);
        }
        if (text.Length > MaxChars)
        {
            return GuardResult.Reject(GuardReasons.TooLong);
        }
        // הטקסט מוצג ב-Angular כטקסט (interpolation), אבל לא מקבלים מראש תגיות או קישורים.
        if (text.IndexOfAny(['<', '>']) >= 0 || LinkPattern().IsMatch(text))
        {
            return GuardResult.Reject(GuardReasons.Markup);
        }

        var isProductReply = ProductTypes.Contains(facts.ResponseType) && facts.Shown.Count > 0;
        if (isProductReply && facts.ResultsChanged)
        {
            return GuardResult.Reject(GuardReasons.ResultsChanged);
        }
        if (isProductReply && facts.GradeDowngraded)
        {
            return GuardResult.Reject(GuardReasons.GradeDowngraded);
        }

        // מספרים: בתשובה עם מוצרים - אף מספר (מחירים/כמויות מוצגים בממשק). בשאר - רק מספר שהלקוחה אמרה או שבמסננים.
        // בתשובה עם מוצרים: מספר מותר רק כשהמשמעות שלו מתאימה לעובדה מאומתת בכרטיס הנכון (ראו NumbersMatchFacts).
        if (isProductReply && !NumbersMatchFacts(text, facts))
        {
            return GuardResult.Reject(GuardReasons.NumberInProductReply);
        }
        if (!isProductReply && NumberPattern().Matches(text).Any(number => !AllowedNumber(number.Value, facts)))
        {
            return GuardResult.Reject(GuardReasons.UnknownNumber);
        }

        // שמות מוצרים: שם מהקטלוג שלא מוצג בתור הזה. ושמות לועזיים (שמות הקטלוג באנגלית) שאינם חלק משם מוצג -
        // תופס חלק מהשמות המומצאים, אבל לא שם מומצא בעברית.
        var shownNames = facts.Shown.Select(card => card.Name).ToArray();
        if (facts.Catalog.Any(product => !shownNames.Contains(product.Name) && text.Contains(product.Name, StringComparison.OrdinalIgnoreCase)))
        {
            return GuardResult.Reject(GuardReasons.UnshownProduct);
        }
        var shownWords = shownNames.SelectMany(name => LatinWordPattern().Matches(name).Select(match => match.Value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (LatinWordPattern().Matches(text).Any(match => !shownWords.Contains(match.Value)))
        {
            return GuardResult.Reject(GuardReasons.UnknownName);
        }

        // סתירה לתוצאות: "לא מצאתי" כשמוצגים מוצרים, או "מצאתי" כשאין.
        if (isProductReply && NoResultsPattern().IsMatch(text))
        {
            return GuardResult.Reject(GuardReasons.ContradictsResults);
        }
        if (facts.ResponseType == ResponseTypes.NoMatches && FoundPattern().IsMatch(text))
        {
            return GuardResult.Reject(GuardReasons.ContradictsResults);
        }

        if (isProductReply)
        {
            var words = LexicalMatcher.Words(text);
            // הבטחות איכות שאין להן בסיס בנתונים.
            if (words.Any(word => PromiseWords.Any(promise => LexicalMatcher.WordsMatch(word, promise))))
            {
                return GuardResult.Reject(GuardReasons.UnsupportedPromise);
            }

            // טענת התאמה להעדפה שלא אומתה באף מוצר מוצג, בלי מילת הסתייגות ("נוחות" כשאף מוצר לא אומת לנוחות).
            var hedged = words.Any(word => HedgeWords.Any(hedge => LexicalMatcher.WordsMatch(word, hedge)));
            var verifiedSomewhere = facts.Shown.SelectMany(card => card.VerifiedPreferences ?? []).ToHashSet();
            if (!hedged && facts.Preferences.Values.Any(preference => !verifiedSomewhere.Contains(preference) && PreferenceEvidence.Covers(text, preference)))
            {
                return GuardResult.Reject(GuardReasons.UnsupportedPreferenceClaim);
            }
            // גם טענה על *חלק* מהעדפה שלא אומתה ("נוחות" מתוך "נוחות וקלות") - כל מילת תוכן של 3 אותיות ומעלה שנאמרת בחיוב.
            // (נמצא בקבלת v7: "נעליים נוחות וקלילות" עבר כי השומר דרש כיסוי של כל ההעדפה.)
            var affirmedText = LexicalMatcher.AffirmedWords(text);
            if (!hedged && facts.Preferences.Values
                    .Where(preference => !verifiedSomewhere.Contains(preference))
                    .SelectMany(LexicalMatcher.ContentTerms)
                    .Any(term => term.Length >= 3 && LexicalMatcher.ContainsTerm(affirmedText, term)))
            {
                return GuardResult.Reject(GuardReasons.UnsupportedPreferenceClaim);
            }

            // תכונה חדשה: מילת תכונה מאוצר התגיות של הקטלוג, שנאמרת בחיוב בטקסט, אבל לא מופיעה בטקסט של אף מוצר מוצג,
            // לא בבקשת הלקוחה ולא בהעדפות (למשל "עמיד למים" על נעל שלא כתוב עליה). היוריסטיקה מוגבלת לאוצר המילים של הקטלוג.
            var affirmed = LexicalMatcher.AffirmedWords(text);
            var shownText = facts.Catalog.Where(product => shownNames.Contains(product.Name))
                .SelectMany(product => product.Tags.Append(product.Description)).SelectMany(LexicalMatcher.Words)
                .Concat(LexicalMatcher.Words(facts.UserMessage))
                .Concat(facts.Preferences.Values.SelectMany(LexicalMatcher.Words))
                .Concat(facts.Shown.SelectMany(card => LexicalMatcher.Words($"{card.Category} {card.Color}")))
                .ToArray();
            var attributeTerms = facts.Catalog.SelectMany(product => product.Tags).SelectMany(LexicalMatcher.ContentTerms).Distinct();
            if (attributeTerms.Any(term => Mentions(affirmed, term) && !LexicalMatcher.ContainsTerm(shownText, term)))
            {
                return GuardResult.Reject(GuardReasons.UnsupportedAttribute);
            }
        }

        return GuardResult.Ok;
    }

    // התאמה מחמירה לזיהוי תכונה בטקסט: המילה (אחרי אות תחילית אחת לכל היותר) שווה למונח או מתחילה בו, ומונח של 3 אותיות ומעלה.
    // מחמירה יותר מ-ContainsTerm של החיפוש, כי כאן התאמת-שווא פוסלת ניסוח תקין ("מידה" מול "מידי", "למה" מול "למים").
    private static bool Mentions(IReadOnlyList<string> words, string term) =>
        term.Length >= 3 && words.Any(word => word.StartsWith(term, StringComparison.Ordinal)
            || (word.Length > term.Length && "בהוכלמש".Contains(word[0]) && word[1..].StartsWith(term, StringComparison.Ordinal)));

    /// <summary>
    /// מספרים בתשובה עם מוצרים: כל מספר מסווג לפי ההקשר הצמוד אליו, ונבדק מול העובדה המתאימה -
    ///   מחיר (₪ / שקל / "במחיר") - חייב להיות מחיר של וריאנט מוצג (כרטיס או אפשרות נוספת), או גבול המחיר שהלקוחה ביקשה;
    ///   מידה ("מידה 38") - חייבת להיות מידה של וריאנט מוצג, או המידה שבמסננים;
    ///   כל מספר אחר (כמות, "נותרו 2") - מותר רק אם הלקוחה עצמה כתבה אותו ("מוצר 2"). כמויות מלאי לא מוצגות בממשק.
    /// כשהמשפט מזכיר שם של מוצר מוצג, המחיר/המידה חייבים להתאים לוריאנטים של *אותו* מוצר, לא של מוצר אחר.
    /// זו עדיין היוריסטיקה: היא בודקת התאמה של מספר למשמעות ולמוצר, לא מבינה כל ניסוח.
    /// </summary>
    private static bool NumbersMatchFacts(string text, MessageFacts facts)
    {
        // יחידת מחיר בלי מספר צמוד ("פחות משלוש מאות שקל") היא טענת מחיר שאי אפשר לבדוק מול הכרטיס.
        foreach (Match unit in PriceUnit().Matches(text))
        {
            var around = text[Math.Max(0, unit.Index - 8)..Math.Min(text.Length, unit.Index + unit.Length + 8)];
            if (!around.Any(char.IsDigit))
            {
                return false;
            }
        }
        foreach (var sentence in SentencePattern().Split(text))
        {
            var named = facts.Shown.Where(card => sentence.Contains(card.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
            var scope = named.Length > 0 ? named : facts.Shown;
            var prices = scope.SelectMany(card => (card.OtherOptions ?? []).Select(option => option.Price).Append(card.Price)).ToHashSet();
            var sizes = scope.SelectMany(card => (card.OtherOptions ?? []).Select(option => option.Size).Append(card.Size)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (Match match in AmountPattern().Matches(sentence))
            {
                var raw = match.Value;
                var before = sentence[Math.Max(0, match.Index - 12)..match.Index];
                var after = sentence[(match.Index + raw.Length)..Math.Min(sentence.Length, match.Index + raw.Length + 6)];
                var isPrice = PriceMarkerBefore().IsMatch(before) || PriceMarkerAfter().IsMatch(after);
                var isSize = !isPrice && SizeMarkerBefore().IsMatch(before);
                if (isPrice)
                {
                    var value = decimal.Parse(raw.Replace(",", ""), System.Globalization.CultureInfo.InvariantCulture);
                    if (!prices.Contains(value) && value != facts.Filters.MaxPrice && value != facts.Filters.MinPrice)
                    {
                        return false;
                    }
                }
                else if (isSize)
                {
                    if (!sizes.Contains(raw) && !string.Equals(raw, facts.Filters.Size, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }
                else if (!facts.UserMessage.Contains(raw, StringComparison.Ordinal))
                {
                    return false;
                }
            }
        }
        return true;
    }

    // מספר מותר מחוץ לתשובות מוצרים: מופיע בהודעת הלקוחה או במסננים המאושרים (מידה, מחיר).
    private static bool AllowedNumber(string number, MessageFacts facts) =>
        facts.UserMessage.Contains(number, StringComparison.Ordinal)
        || (facts.ResponseType == ResponseTypes.Clarification && facts.SizeValues?.Contains(number) == true)
        || number == facts.Filters.Size
        || number == facts.Filters.MaxPrice?.ToString(System.Globalization.CultureInfo.InvariantCulture)
        || number == facts.Filters.MinPrice?.ToString(System.Globalization.CultureInfo.InvariantCulture);

    [GeneratedRegex(@"\d+")]
    private static partial Regex NumberPattern();

    // סכום או מספר: 249 / 1,249 / 249.90
    [GeneratedRegex(@"\d{1,3}(?:,\d{3})+(?:\.\d+)?|\d+(?:\.\d+)?")]
    private static partial Regex AmountPattern();

    // סמני הקשר (יחידות ומילות יחס), לא תבניות תשובה: ₪ / "מחיר" / "ב-" לפני המספר, ₪ / שקל / ש"ח אחריו.
    [GeneratedRegex(@"(?:₪|מחיר|עולה|עולות|עולים|ב-|ב־)\s*$")]
    private static partial Regex PriceMarkerBefore();

    [GeneratedRegex(@"^\s*(?:₪|ש""ח|שקל|ש״ח)")]
    private static partial Regex PriceMarkerAfter();

    [GeneratedRegex(@"₪|ש""ח|ש״ח|שקל")]
    private static partial Regex PriceUnit();

    [GeneratedRegex(@"מיד(?:ה|ות)\s*$")]
    private static partial Regex SizeMarkerBefore();

    [GeneratedRegex(@"(?<=[.!?\n])\s+")]
    private static partial Regex SentencePattern();

    [GeneratedRegex(@"https?://|www\.", RegexOptions.IgnoreCase)]
    private static partial Regex LinkPattern();

    // מילה לועזית של 4 אותיות ומעלה (מאפשר EU / M / XL של מידות).
    [GeneratedRegex(@"[A-Za-z]{4,}")]
    private static partial Regex LatinWordPattern();

    [GeneratedRegex(@"(?:לא|לצערי לא)\s+(?:מצאתי|נמצא|נמצאו|הצלחתי למצוא)|אין\s+(?:לי\s+)?(?:מוצרים|תוצאות|התאמות)")]
    private static partial Regex NoResultsPattern();

    [GeneratedRegex(@"(?<!לא\s)(?<!לא\s\S+\s)\bמצאתי\b")]
    private static partial Regex FoundPattern();
}
