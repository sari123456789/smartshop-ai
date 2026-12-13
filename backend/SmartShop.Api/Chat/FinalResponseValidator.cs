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
    IReadOnlyList<ResultReference>? NewResults);

public sealed class ResponseValidationException(string reason) : Exception(reason);

/// <summary>
/// Turns the model's provisional decision into a verified response. Variant IDs must come from the
/// matching receipt of this run, bound to the current filter version, and are re-read from the database.
/// All user-facing product facts come from the database, rendered with deterministic templates.
/// </summary>
public sealed class FinalResponseValidator(SmartShopDbContext db)
{
    private static readonly CultureInfo Hebrew = CultureInfo.GetCultureInfo("he-IL");
    private const int MaxEvidenceChars = 200;

    public async Task<ValidatedDecision> ValidateAsync(WorkingState state, IReadOnlyList<ToolReceipt> receipts, AiChatResponse decision, CancellationToken cancellationToken)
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
                    : GradeEvidence(decision.RecommendationEvidence, state.Preferences.Values.ToArray());
                var cards = await BuildCardsAsync(exact, 1, (product, variant) => VariantLookup.Matches(product, variant, state.Filters), _ => null, cancellationToken, grade);
                if (cards.Count == 0)
                {
                    return NoLongerAvailable();
                }
                if (grade is null)
                {
                    return new ValidatedDecision(ResponseTypes.Recommendations, RecommendationMessage(cards, state.Preferences),
                        cards, [], null, ToReferences(cards, ResultKind.Exact));
                }

                // Only products with verified evidence are recommendations. The rest pass every hard filter but
                // are shown as alternatives, numbered after the recommendations (positions stay unique).
                var verified = cards.Where(card => card.PreferenceMatch == PreferenceMatches.Matched)
                    .Select((card, index) => card with { Position = index + 1 }).ToList();
                var unverified = cards.Where(card => card.PreferenceMatch != PreferenceMatches.Matched)
                    .Select((card, index) => card with { Position = verified.Count + index + 1 }).ToList();
                return new ValidatedDecision(
                    verified.Count > 0 ? ResponseTypes.Recommendations : ResponseTypes.Alternatives,
                    RecommendationMessage(cards, state.Preferences),
                    verified, unverified, null,
                    [.. ToReferences(verified, ResultKind.Exact), .. ToReferences(unverified, ResultKind.Alternative)]);
            }
            case ResponseTypes.Alternatives:
            {
                Require(alternative.Length > 0 && exact.Length == 0 && referenced.Length == 0, "alternatives must contain only alternative variant IDs.");
                var receipt = receipts.LastOrDefault(item => item.Tool == ReceiptTool.Alternatives);
                RequireAuthorized(receipt, state, alternative);
                var constraint = VariantLookup.ToFilters(receipt!.AppliedConstraint!);
                var cards = await BuildCardsAsync(alternative, 1,
                    (product, variant) => VariantLookup.Matches(product, variant, constraint) && DiffersAsRelaxed(variant, state.Filters, receipt.RelaxationType!),
                    variant => DescribeDifference(variant, state.Filters, receipt.RelaxationType!),
                    cancellationToken);
                return cards.Count == 0
                    ? NoLongerAvailable()
                    : new ValidatedDecision(ResponseTypes.Alternatives, "לא נמצאה התאמה מדויקת. אלה חלופות קרובות, וההבדל מהבקשה מצוין בכל מוצר:", [], cards, null, ToReferences(cards, ResultKind.Alternative));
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
                var question = decision.Message.Trim();
                Require(question.Length is > 0 and <= ChatLimits.MaxClarificationChars, "A clarification needs a short question.");
                return new ValidatedDecision(ResponseTypes.Clarification, question, [], [], question, null);
            }
            case ResponseTypes.NoMatches:
                RequireNoIds(exact, alternative, referenced);
                return new ValidatedDecision(ResponseTypes.NoMatches, "לא נמצאו מוצרים זמינים שתואמים לכל הדרישות. אפשר לשנות את אחת הדרישות ולנסות שוב.", [], [], null, []);
            case ResponseTypes.OutOfScope:
                RequireNoIds(exact, alternative, referenced);
                return new ValidatedDecision(ResponseTypes.OutOfScope, "אני יכול לעזור רק בחיפוש מוצרים בקטלוג החנות.", [], [], null, null);
            case ResponseTypes.Reset:
                RequireNoIds(exact, alternative, referenced);
                Require(state.ResetApplied, "A reset response requires an approved reset in this run.");
                return new ValidatedDecision(ResponseTypes.Reset, "התחלנו חיפוש חדש. מה תרצו לחפש?", [], [], null, []);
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
    /// A recommendation counts as matching a soft preference only when the model's quote (1) appears in THIS
    /// product's own description or tags and (2) covers every content term of an approved preference.
    /// A real but unrelated quote ("עור" for "נוחות") or a quote from another product is not evidence.
    /// Unverified products may still be shown because they pass every hard filter, but are labelled as such.
    /// </summary>
    private static Func<ProductCatalogDto, ProductCard, ProductCard> GradeEvidence(IReadOnlyList<RecommendationEvidence> evidence, IReadOnlyList<string> preferences) =>
        (product, card) =>
        {
            var quote = evidence
                .Where(item => item.VariantId == card.VariantId && !string.IsNullOrWhiteSpace(item.Quote) && item.Quote.Length <= MaxEvidenceChars)
                .Select(item => item.Quote.Trim())
                .FirstOrDefault(candidate =>
                    (LexicalMatcher.IsAffirmedIn(product.Description, candidate) || product.Tags.Any(tag => LexicalMatcher.IsAffirmedIn(tag, candidate)))
                    && preferences.Any(preference => LexicalMatcher.CoversPreference(candidate, preference)));
            return quote is null
                ? card with { PreferenceMatch = PreferenceMatches.Unverified }
                : card with { PreferenceMatch = PreferenceMatches.Matched, MatchReason = quote };
        };

    private static string RecommendationMessage(IReadOnlyList<ProductCard> cards, IReadOnlyDictionary<string, string> preferences)
    {
        if (preferences.Count == 0)
        {
            return cards.Count == 1 ? "מצאתי מוצר אחד שעומד בכל המסננים:" : $"מצאתי {cards.Count} מוצרים שעומדים בכל המסננים:";
        }

        // Hard filters are guaranteed; the soft preference is claimed only where catalog text supports it.
        var label = string.Join(", ", preferences.Values);
        var matched = cards.Count(card => card.PreferenceMatch == PreferenceMatches.Matched);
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
        variant.StockQuantity == 0 ? "out_of_stock" : variant.StockQuantity <= 3 ? "low_stock" : "in_stock",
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
