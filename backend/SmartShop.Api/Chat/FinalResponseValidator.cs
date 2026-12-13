using System.Globalization;
using SmartShop.Api.Agent;
using SmartShop.Api.Data;
using SmartShop.Api.DTOs;
using SmartShop.Api.Mcp;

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
                var cards = await BuildCardsAsync(exact, 1, (product, variant) => VariantLookup.Matches(product, variant, state.Filters), _ => null, cancellationToken);
                return cards.Count == 0
                    ? NoLongerAvailable()
                    : new ValidatedDecision(ResponseTypes.Recommendations,
                        cards.Count == 1 ? "מצאתי מוצר אחד שמתאים לכל הדרישות:" : $"מצאתי {cards.Count} מוצרים שמתאימים לכל הדרישות:",
                        cards, [], null, ToReferences(cards, ResultKind.Exact));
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
        CancellationToken cancellationToken)
    {
        var cards = new List<ProductCard>();
        foreach (var variantId in variantIds)
        {
            var details = await VariantLookup.FindAsync(db, variantId, cancellationToken);
            // Inactive, out-of-stock, or price/attribute drift since the tool call: silently excluded.
            if (details.Status == VariantStatus.Found && isValid(details.Product!, details.Variant!))
            {
                cards.Add(ToCard(firstPosition + cards.Count, details.Product!, details.Variant!, difference(details.Variant!)));
            }
        }
        return cards;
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
