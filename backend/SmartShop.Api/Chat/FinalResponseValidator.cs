using System.Globalization;
using SmartShop.Api.Agent;
using SmartShop.Api.Data;
using SmartShop.Api.DTOs;
using SmartShop.Api.Mcp;
using SmartShop.Api.Semantic;

namespace SmartShop.Api.Chat;

public sealed record ValidatedDecision(
    string ResponseType,
    string Message,
    IReadOnlyList<ProductCard> Products,
    IReadOnlyList<ProductCard> Alternatives,
    string? ClarificationQuestion,
    // null keeps the previous result references; an empty list clears them.
    IReadOnlyList<ResultReference>? NewResults,
    // עדכון היסטוריית העימוד שיישמר ב-CommitAsync, רק אחרי שהתשובה אומתה. null = לא נוגעים בהיסטוריה.
    SearchPage? Page = null,
    // סיכום עובדתי לממשק ("הוצגו X מתוך Y", האם יש עוד) - מוצג בנפרד מהטקסט השיחתי.
    ResultSummary? Summary = null,
    // מקור הטקסט: model = הניסוח של Gemini עבר את השומר; fallback = ניסוח דטרמיניסטי בטוח.
    string MessageSource = MessageSources.Fallback,
    // קוד סיבה קבוע כשנבחר Fallback (ראו GuardReasons); null כשהטקסט של המודל הוצג.
    string? FallbackReason = null,
    // אותות פנימיים לשומר: האם התוצאות או דרגות ההתאמה השתנו מאז שהמודל כתב את הטקסט.
    bool ResultsChanged = false,
    bool GradeDowngraded = false);

public static class MessageSources
{
    public const string Model = "model";
    public const string Fallback = "fallback";
}

/// <summary>
/// מה להוסיף להיסטוריית "מה כבר הוצג" של החיפוש.
/// SearchKey - טביעת האצבע של החיפוש. אם שונה מזו שבסשן (או Restart) - ההיסטוריה מתחילה מחדש.
/// ShownProductIds - רק מוצרים שהוצגו בפועל ללקוחה בתור הזה (לא כאלה שנשלפו ולא הוצגו).
/// </summary>
public sealed record SearchPage(string? SearchKey, IReadOnlyList<int> ShownProductIds, bool Restart)
{
    /// <summary>ההיסטוריה אחרי התור: איחוד עם הקיימת אם זה אותו חיפוש, אחרת רק המוצרים של התור.</summary>
    // currentKey=null (סשן מ-v4) לא מתאחד: ההיסטוריה מתחילה מהתור הנוכחי.
    public IReadOnlyList<int> Merge(string? currentKey, IReadOnlyList<int> currentShown) =>
        !Restart && SearchKey is not null && SearchKey == currentKey
            ? currentShown.Concat(ShownProductIds).Distinct().ToArray()
            : ShownProductIds.Distinct().ToArray();
}

public sealed class ResponseValidationException(string reason) : Exception(reason);

/// <summary>
/// Turns the model's provisional decision into a verified response. Variant IDs must come from the
/// matching receipt of this run, bound to the current filter version, and are re-read from the database.
///
/// חלוקת האחריות בניסוח:
///   - C# (כאן): כל העובדות - אילו מוצרים, מחירים, מלאי, דרגת התאמה, "X מתוך Y". הן מוצגות בכרטיסים ובסיכום.
///   - Gemini: הטקסט השיחתי (decision.Message). הוא מוצג רק אם עבר את MessageGuard מול העובדות המאומתות.
///   - הניסוח הדטרמיניסטי (התבניות למטה) הוא Fallback בלבד: כשהטקסט חסר, נפסל, או נכתב לפני שהעובדות השתנו.
/// הטקסט אף פעם לא משנה את המוצרים, את מצב השיחה או את העימוד - אלה נקבעים לפני שבכלל בודקים אותו.
/// </summary>
public sealed class FinalResponseValidator(SmartShopDbContext db)
{
    private static readonly CultureInfo Hebrew = CultureInfo.GetCultureInfo("he-IL");
    private const int MaxEvidenceChars = 200;

    public async Task<ValidatedDecision> ValidateAsync(WorkingState state, IReadOnlyList<ToolReceipt> receipts, AiChatResponse decision,
        CancellationToken cancellationToken, string userMessage = "")
    {
        // שלב 1: אימות העובדות (בדיוק כמו קודם - לא הוחלש). התוצאה כוללת ניסוח Fallback.
        var validated = await ValidateFactsAsync(state, receipts, decision, cancellationToken);

        // שלב 2: האם אפשר להציג את הניסוח של Gemini במקום ה-Fallback?
        // סוג התשובה השתנה באימות (למשל המוצרים אזלו -> no_matches): הטקסט נכתב למצב אחר.
        // החריג היחיד: recommendations שהפכו ל-alternatives כי אף מוצר לא אומת - המודל קיבל את הדרגות הצפויות מראש.
        var typeChanged = validated.ResponseType != decision.ResponseType
            && !(decision.ResponseType == ResponseTypes.Recommendations && validated.ResponseType == ResponseTypes.Alternatives);
        if (typeChanged)
        {
            return validated with { FallbackReason = GuardReasons.ResultsChanged };
        }
        // התאוששות ממזהים לא מורשים: המוצרים עצמם אומתו כאן במלואם (קבלה, גרסה, DB), אבל הטקסט נכתב על
        // מוצרים אחרים - לכן תמיד Fallback, בלי לבדוק את הטקסט בכלל.
        if (decision.IdsRecovered is not null)
        {
            return validated with { FallbackReason = GuardReasons.IdsRecovered };
        }
        var facts = new MessageFacts(validated.ResponseType, [.. validated.Products, .. validated.Alternatives], state.Preferences, state.Filters,
            userMessage, await LoadCatalogTextAsync(cancellationToken), validated.GradeDowngraded, validated.ResultsChanged,
            (await CatalogVocabulary.LoadAsync(db, cancellationToken)).Sizes.Select(size => size.Value).ToHashSet());
        var guard = MessageGuard.Check(decision.Message, facts);
        if (!guard.Accepted)
        {
            return validated with { FallbackReason = guard.Reason };
        }
        var message = decision.Message.Trim();
        return validated with
        {
            Message = message,
            MessageSource = MessageSources.Model,
            ClarificationQuestion = validated.ClarificationQuestion is null ? null : message
        };
    }

    // שמות וטקסטים של הקטלוג לשומר (40 מוצרים; קריאה אחת קטנה לכל תור).
    private async Task<IReadOnlyList<CatalogText>> LoadCatalogTextAsync(CancellationToken cancellationToken) =>
        await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
            db.Products.AsQueryable().Select(product => new CatalogText(product.Name, product.Description, product.Tags)), cancellationToken);

    private async Task<ValidatedDecision> ValidateFactsAsync(WorkingState state, IReadOnlyList<ToolReceipt> receipts, AiChatResponse decision, CancellationToken cancellationToken)
    {
        var exact = decision.RecommendedVariantIds.Distinct().ToArray();
        var alternative = decision.AlternativeVariantIds.Distinct().ToArray();
        var referenced = decision.ReferencedVariantIds.Distinct().ToArray();

        switch (decision.ResponseType)
        {
            case ResponseTypes.Recommendations:
            {
                Require(exact.Length > 0 && alternative.Length == 0 && referenced.Length == 0, "recommendations must contain only exact variant IDs.");
                var receipt = receipts.LastOrDefault(item => item.Tool == ReceiptTool.Search);
                RequireAuthorized(receipt, state, exact);
                var grade = state.Preferences.Count == 0
                    ? null
                    : GradeEvidence(decision.RecommendationEvidence, state.Preferences);
                var cards = await BuildCardsAsync(exact, 1, (product, variant) => VariantLookup.Matches(product, variant, state.Filters), _ => null, cancellationToken, grade);
                if (cards.Count == 0)
                {
                    return NoLongerAvailable();
                }
                // רק מוצרים שהוצגו בפועל נכנסים להיסטוריה (cards אחרי סינון זמינות, לא כל מה שהחיפוש החזיר).
                var page = ToPage(receipt!, cards);
                var summary = Summarize(receipt!, page, state);
                // מוצר שהמודל בחר נפל באימות (אזל/מחיר השתנה) - הטקסט שלו אולי מתאר אותו.
                var changed = cards.Count < exact.Length;
                // הדרגה הסופית נמוכה מזו שנמסרה למודל בזמן החיפוש (למשל ציטוט שגוי) - הטקסט נכתב לפי הדרגה הישנה.
                var downgraded = cards.Any(card => receipt!.ExpectedMatches.TryGetValue(card.ProductId, out var expected)
                    && PreferenceEvidence.Rank(card.PreferenceMatch) < PreferenceEvidence.Rank(expected));
                if (grade is null)
                {
                    return new ValidatedDecision(ResponseTypes.Recommendations, RecommendationMessage(cards, state.Preferences),
                        cards, [], null, ToReferences(cards, ResultKind.Exact), page, summary, ResultsChanged: changed);
                }

                // Only products with every preference verified are recommendations. The rest (partial/unverified) pass
                // every hard filter but are shown as alternatives, numbered after the recommendations (positions stay unique).
                var verified = cards.Where(card => card.PreferenceMatch == PreferenceMatches.Matched)
                    .Select((card, index) => card with { Position = index + 1 }).ToList();
                // חלקיים קודם (יש להם לפחות העדפה אחת מאומתת), אחריהם ללא אימות.
                var rest = cards.Where(card => card.PreferenceMatch != PreferenceMatches.Matched)
                    .OrderBy(card => card.PreferenceMatch == PreferenceMatches.Partial ? 0 : 1)
                    .Select((card, index) => card with { Position = verified.Count + index + 1 }).ToList();
                return new ValidatedDecision(
                    verified.Count > 0 ? ResponseTypes.Recommendations : ResponseTypes.Alternatives,
                    RecommendationMessage(cards, state.Preferences),
                    verified, rest, null,
                    [.. ToReferences(verified, ResultKind.Exact), .. ToReferences(rest, ResultKind.Alternative)], page, summary,
                    ResultsChanged: changed, GradeDowngraded: downgraded);
            }
            case ResponseTypes.Alternatives:
            {
                Require(alternative.Length > 0 && exact.Length == 0 && referenced.Length == 0, "alternatives must contain only alternative variant IDs.");
                var receipt = receipts.LastOrDefault(item => item.Tool == ReceiptTool.Alternatives);
                RequireAuthorized(receipt, state, alternative);
                var constraint = VariantLookup.ToFilters(receipt!.AppliedConstraint!);
                var variantCards = await BuildCardsAsync(alternative, 1,
                    (product, variant) => VariantLookup.Matches(product, variant, constraint) && DiffersAsRelaxed(variant, state.Filters, receipt.RelaxationType!),
                    variant => DescribeDifference(variant, state.Filters, receipt.RelaxationType!),
                    cancellationToken);
                // כרטיס אחד לכל מוצר (כמו בחיפוש הרגיל). הווריאנט הראשון שהמודל בחר הוא הכרטיס, והשאר נשמרים בו
                // כ"אפשרויות נוספות" - כל אחד עם ההבדל המאומת שלו. המיקומים ממוספרים מחדש ברצף.
                var cards = variantCards.GroupBy(card => card.ProductId)
                    .Select((group, index) => group.First() with
                    {
                        Position = index + 1,
                        OtherOptions = group.Skip(1).Select(card => new VariantChoice(card.VariantId, card.Color, card.Size, card.Price, card.Availability, card.Difference)).ToArray() is { Length: > 0 } options ? options : null
                    })
                    .ToList();
                return cards.Count == 0
                    ? NoLongerAvailable()
                    : new ValidatedDecision(ResponseTypes.Alternatives, "לא נמצאה התאמה מדויקת. אלה חלופות קרובות, וההבדל מהבקשה מצוין בכל מוצר:", [], cards, null,
                        ToReferences(cards, ResultKind.Alternative), ResultsChanged: variantCards.Count < alternative.Length);
            }
            case ResponseTypes.ProductDetails or ResponseTypes.Availability:
            {
                Require(referenced.Length == 1 && exact.Length == 0 && alternative.Length == 0, $"{decision.ResponseType} must reference exactly one variant.");
                var tool = decision.ResponseType == ResponseTypes.ProductDetails ? ReceiptTool.Details : ReceiptTool.Availability;
                Require(receipts.Any(item => item.Tool == tool && item.VariantIds.Contains(referenced[0])), "The referenced variant was not resolved by the matching tool in this run.");
                var position = state.PreviousResults.Single(item => item.VariantId == referenced[0]).Position;
                var details = await VariantLookup.FindAsync(db, referenced[0], cancellationToken);
                if (details.Product is null || details.Variant is null || details.Status is VariantStatus.InactiveProduct or VariantStatus.InactiveVariant)
                {
                    return new ValidatedDecision(decision.ResponseType, "המוצר הזה כבר אינו זמין בחנות.", [], [], null, null);
                }
                var card = ToCard(position, details.Product, details.Variant, null);
                var message = decision.ResponseType == ResponseTypes.ProductDetails
                    ? $"פרטי המוצר {card.Name}:"
                    : details.Status == VariantStatus.Found
                        ? $"{card.Name} בצבע {card.Color} במידה {card.Size} זמין במלאי, במחיר {FormatPrice(card.Price)}."
                        : $"{card.Name} בצבע {card.Color} במידה {card.Size} אזל כרגע מהמלאי.";
                return new ValidatedDecision(decision.ResponseType, message, [card], [], null, null);
            }
            case ResponseTypes.Clarification:
            {
                RequireNoIds(exact, alternative, referenced);
                // השאלה עצמה נבחרת בשלב השומר (הניסוח של Gemini); כאן רק Fallback בטוח אם היא תיפסל.
                const string fallbackQuestion = "אפשר לפרט קצת יותר מה תרצי לחפש?";
                return new ValidatedDecision(ResponseTypes.Clarification, fallbackQuestion, [], [], fallbackQuestion, null);
            }
            case ResponseTypes.NoMatches:
            {
                RequireNoIds(exact, alternative, referenced);
                var receipt = receipts.LastOrDefault(item => item.Tool == ReceiptTool.Search);
                if (receipt is { Intent: SearchIntents.More, ExcludedCount: > 0 } && receipt.FilterVersion == state.FilterVersion && receipt.VariantIds.Count == 0)
                {
                    // "עוד" אחרי שכל המוצרים כבר הוצגו: לא "אין התאמות", אלא "אין עוד". התוצאות וההיסטוריה נשמרות.
                    return new ValidatedDecision(ResponseTypes.NoMatches,
                        "אין מוצרים נוספים בחיפוש הזה - כל המוצרים המתאימים כבר הוצגו. אפשר לשנות דרישה או להתחיל חיפוש חדש.",
                        [], [], null, null, Summary: new ResultSummary(receipt.TotalMatches, receipt.TotalMatches, false));
                }
                return new ValidatedDecision(ResponseTypes.NoMatches, "לא נמצאו מוצרים זמינים שתואמים לכל הדרישות. אפשר לשנות את אחת הדרישות ולנסות שוב.", [], [], null, [],
                    receipt is not null && receipt.FilterVersion == state.FilterVersion ? new SearchPage(receipt.SearchKey, [], Restart: true) : null);
            }
            case ResponseTypes.Conversational:
                // ברכה/תודה/שיחת חולין: אין מוצרים ואין שינוי בתוצאות הקודמות. הטקסט מגיע מ-Gemini דרך השומר.
                RequireNoIds(exact, alternative, referenced);
                return new ValidatedDecision(ResponseTypes.Conversational, "בשמחה. אפשר להמשיך לחפש מוצרים בקטלוג בכל רגע.", [], [], null, null);
            case ResponseTypes.OutOfScope:
                RequireNoIds(exact, alternative, referenced);
                return new ValidatedDecision(ResponseTypes.OutOfScope, "אני יכול לעזור רק בחיפוש מוצרים בקטלוג החנות.", [], [], null, null);
            case ResponseTypes.Reset:
                RequireNoIds(exact, alternative, referenced);
                Require(state.ResetApplied, "A reset response requires an approved reset in this run.");
                return new ValidatedDecision(ResponseTypes.Reset, "התחלנו חיפוש חדש. מה תרצו לחפש?", [], [], null, [], new SearchPage(null, [], Restart: true));
            default:
                throw new ResponseValidationException($"Unsupported response type '{decision.ResponseType}'.");
        }
    }

    private static void RequireAuthorized(ToolReceipt? receipt, WorkingState state, IReadOnlyCollection<int> ids)
    {
        // Only the most recent receipt of the relevant tool counts, and only if the filters have not changed since.
        Require(receipt is not null, "No receipt authorizes these results.");
        Require(receipt!.FilterVersion == state.FilterVersion, "The receipt is stale: filters changed after it was produced.");
        var unauthorized = ids.Where(id => !receipt.VariantIds.Contains(id)).ToArray();
        Require(unauthorized.Length == 0, $"Variant IDs not returned by the current receipt: {string.Join(", ", unauthorized)}.");
    }

    private async Task<List<ProductCard>> BuildCardsAsync(
        IEnumerable<int> variantIds,
        int firstPosition,
        Func<ProductCatalogDto, ProductVariantDto, bool> isValid,
        Func<ProductVariantDto, string?> difference,
        CancellationToken cancellationToken,
        Func<ProductCatalogDto, ProductCard, ProductCard>? annotate = null)
    {
        var cards = new List<ProductCard>();
        foreach (var variantId in variantIds)
        {
            var details = await VariantLookup.FindAsync(db, variantId, cancellationToken);
            // Inactive, out-of-stock, or price/attribute drift since the tool call: silently excluded.
            if (details.Status == VariantStatus.Found && isValid(details.Product!, details.Variant!))
            {
                var card = ToCard(firstPosition + cards.Count, details.Product!, details.Variant!, difference(details.Variant!));
                cards.Add(annotate is null ? card : annotate(details.Product!, card));
            }
        }
        return cards;
    }

    /// <summary>
    /// בדיקת ראיות לכל העדפה בנפרד (קודם היה Any: העדפה אחת מאומתת הספיקה כדי לסמן "מתאים" לכולן).
    /// העדפה מאומתת למוצר רק כשיש ציטוט שמשויך למוצר הזה (ולהעדפה הזו, אם צוין מפתח), שמופיע בטקסט של
    /// המוצר הזה עצמו (תיאור או תגית) ולא בשלילה, ושמכסה את כל מילות התוכן של ההעדפה.
    /// ציטוט אמיתי אך לא קשור ("עור" ל"נוחות"), או ציטוט ממוצר אחר, אינו ראיה.
    /// matched = כל ההעדפות אומתו; partial = חלקן; unverified = אף אחת.
    /// </summary>
    private static Func<ProductCatalogDto, ProductCard, ProductCard> GradeEvidence(IReadOnlyList<RecommendationEvidence> evidence, IReadOnlyDictionary<string, string> preferences) =>
        (product, card) =>
        {
            var quotes = evidence
                .Where(item => item.VariantId == card.VariantId && !string.IsNullOrWhiteSpace(item.Quote) && item.Quote.Length <= MaxEvidenceChars)
                // המפתח מתקבל כ-"preference.feature" (כמו בשדות של search_products) או "feature"; בהעדפות השמורות הוא "feature".
                .Select(item => (PreferenceKey: item.PreferenceKey?.Trim() is { } k && k.StartsWith("preference.", StringComparison.Ordinal) ? k["preference.".Length..] : item.PreferenceKey?.Trim(),
                    Quote: item.Quote.Trim()))
                .Where(item => PreferenceEvidence.IsGroundedIn(product.Description, product.Tags, item.Quote))
                .ToArray();
            var verified = new List<string>();
            var reasons = new List<string>();
            var evidenceItems = new List<PreferenceEvidenceItem>();
            foreach (var (key, value) in preferences.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                var quote = quotes.FirstOrDefault(item =>
                    (string.IsNullOrWhiteSpace(item.PreferenceKey) || item.PreferenceKey == key) && PreferenceEvidence.Covers(item.Quote, value)).Quote;
                if (quote is not null)
                {
                    verified.Add(value);
                    evidenceItems.Add(new PreferenceEvidenceItem(value, quote));
                    if (!reasons.Contains(quote)) reasons.Add(quote);
                }
            }
            var unverified = preferences.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value).Except(verified).ToArray();
            // אותה פונקציית דרגה שבה השתמשנו בזמן החיפוש (expectedMatch) - כדי ששני השלבים יסכימו.
            var match = PreferenceEvidence.Grade(verified.Count, preferences.Count)!;
            return card with
            {
                PreferenceMatch = match,
                MatchReason = reasons.Count == 0 ? null : string.Join(" · ", reasons),
                VerifiedPreferences = verified,
                UnverifiedPreferences = unverified,
                Evidence = evidenceItems
            };
        };

    // ההיסטוריה של התור: המוצרים שהוצגו בפועל, תחת מפתח החיפוש של הקבלה.
    // רק "עוד" (intent=more) ממשיך את ההיסטוריה. כל חיפוש אחר מציג שוב את העמוד הראשון, ולכן גם המונה מתחיל ממנו -
    // אחרת "הוצגו 10 מתוך 10" מופיע ליד חמשת המוצרים הראשונים (נמצא בפרודקשן). שאלה כללית לא מריצה חיפוש ולא נוגעת בהיסטוריה.
    private static SearchPage ToPage(ToolReceipt receipt, IEnumerable<ProductCard> shown) => new(
        receipt.SearchKey,
        shown.Select(card => card.ProductId).Distinct().ToArray(),
        Restart: receipt.Intent != SearchIntents.More);

    // סיכום עובדתי לממשק: Shown = מוצרים ייחודיים שהוצגו בחיפוש הזה עד עכשיו (כולל התור), Total = ספירת SQL של המסננים.
    // לא חלק מהטקסט - Angular מציג אותו בנפרד, כך שהניסוח השיחתי לא צריך (ולא מורשה) לחזור על מספרים.
    private static ResultSummary? Summarize(ToolReceipt receipt, SearchPage page, WorkingState state)
    {
        if (receipt.TotalMatches <= 0 || receipt.SearchKey is null)
        {
            return null;
        }
        var shown = page.Merge(state.SearchKey, state.ShownProductIds).Count;
        return new ResultSummary(Math.Min(shown, receipt.TotalMatches), receipt.TotalMatches, shown < receipt.TotalMatches);
    }

    private static string RecommendationMessage(IReadOnlyList<ProductCard> cards, IReadOnlyDictionary<string, string> preferences)
    {
        if (preferences.Count == 0)
        {
            return cards.Count == 1 ? "מצאתי מוצר אחד שעומד בכל המסננים:" : $"מצאתי {cards.Count} מוצרים שעומדים בכל המסננים:";
        }

        // Hard filters are guaranteed; the soft preference is claimed only where catalog text supports it.
        var label = string.Join(", ", preferences.Values);
        var matched = cards.Count(card => card.PreferenceMatch == PreferenceMatches.Matched);
        var partial = cards.Count(card => card.PreferenceMatch == PreferenceMatches.Partial);
        if (matched == 0 && partial > 0)
        {
            return $"לא מצאתי מוצר שהתיאור שלו תומך בכל ההעדפות \"{label}\". כחלופות, אלה מוצרים שעומדים במסננים, ובכל מוצר מצוין אילו העדפות אומתו:";
        }
        if (matched == cards.Count)
        {
            return matched == 1
                ? $"מצאתי מוצר אחד שעומד במסננים ומתואר כמתאים להעדפה \"{label}\":"
                : $"מצאתי {matched} מוצרים שעומדים במסננים ומתוארים כמתאימים להעדפה \"{label}\":";
        }
        if (matched == 0)
        {
            return $"לא מצאתי מוצר שהתיאור שלו תומך בהעדפה \"{label}\". כחלופות, אלה מוצרים שעומדים במסננים אך ללא ראיה להעדפה:";
        }
        return matched == 1
            ? $"מצאתי מוצר אחד שמתואר כמתאים להעדפה \"{label}\". מתחתיו חלופות שעומדות במסננים, אך ללא ראיה להעדפה:"
            : $"מצאתי {matched} מוצרים שמתוארים כמתאימים להעדפה \"{label}\". מתחתם חלופות שעומדות במסננים, אך ללא ראיה להעדפה:";
    }

    private static bool DiffersAsRelaxed(ProductVariantDto variant, SearchFilters original, string relaxation) =>
        relaxation == "price" ? variant.Price > original.MaxPrice : variant.ColorSlug != original.Color;

    private static string DescribeDifference(ProductVariantDto variant, SearchFilters original, string relaxation) =>
        relaxation == "price"
            ? $"מחיר גבוה ב-{FormatPrice(variant.Price - original.MaxPrice!.Value)} מהתקציב"
            : $"בצבע {variant.ColorNameHe} במקום הצבע שביקשת";

    private static ProductCard ToCard(int position, ProductCatalogDto product, ProductVariantDto variant, string? difference) => new(
        position, product.Id, variant.Id, product.Name, product.Description, product.CategoryNameHe,
        variant.ColorNameHe, variant.ColorHexCode, variant.Size, variant.Price,
        StockLevels.Of(variant.StockQuantity),
        product.ImagePath, difference);

    private static List<ResultReference> ToReferences(IEnumerable<ProductCard> cards, string kind) =>
        cards.Select(card => new ResultReference(card.Position, card.VariantId, card.ProductId, kind)).ToList();

    private static ValidatedDecision NoLongerAvailable() =>
        new(ResponseTypes.NoMatches, "המוצרים שנמצאו כבר אינם זמינים במחיר ובמלאי המבוקשים.", [], [], null, []);

    private static string FormatPrice(decimal price) => price.ToString("₪#,0.##", Hebrew);

    private static void RequireNoIds(int[] exact, int[] alternative, int[] referenced) =>
        Require(exact.Length == 0 && alternative.Length == 0 && referenced.Length == 0, "This response type must not contain variant IDs.");

    private static void Require(bool condition, string reason)
    {
        if (!condition)
        {
            throw new ResponseValidationException(reason);
        }
    }
}
