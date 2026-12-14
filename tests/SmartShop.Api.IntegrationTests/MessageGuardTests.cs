using SmartShop.Api.Agent;
using SmartShop.Api.Chat;
using Xunit;

namespace SmartShop.Api.IntegrationTests;

/// <summary>
/// בדיקות השומר (MessageGuard) עם "מודל מתוסרט" שכותב טקסטים תקינים ושגויים בכוונה.
/// אלה בדיקות של היוריסטיקות מוגדרות - לא הוכחה שכל טקסט חופשי שגוי ייתפס.
/// </summary>
public sealed class MessageGuardTests
{
    private static readonly CatalogText Classic = new("Classic Comfort", "נעלי הליכה רכות ונוחות עם סוליה גמישה, מתאימות ליום ארוך בעיר.", ["נעלי הליכה", "נוחות", "יומיומי", "עור"]);
    private static readonly CatalogText Runner = new("Northline Runner", "נעלי ריצה קלות עם תמיכה יציבה ואוורור לאימון וליום יום.", ["ריצה", "ספורט", "קל משקל", "נושם"]);
    private static readonly CatalogText Storm = new("Storm Boot", "מגפיים לחורף.", ["מגפיים", "עמיד למים"]);
    private static readonly CatalogText[] Catalog = [Classic, Runner, Storm];

    private static ProductCard Card(CatalogText product, string? match = null, string[]? verified = null, string[]? unverified = null,
        decimal price = 249m, string size = "38") =>
        new(1, product.Name.Length, product.Name.Length * 10, product.Name, product.Description, "נעליים", "לבן", "#fff", size, price, "in_stock",
            null, null, match, null, verified, unverified);

    private static MessageFacts Facts(string type, ProductCard[] shown, Dictionary<string, string>? preferences = null, string user = "נעליים",
        SearchFilters? filters = null, bool downgraded = false, bool changed = false) =>
        new(type, shown, preferences ?? [], filters ?? new SearchFilters { Category = "shoes" }, user, Catalog, downgraded, changed,
            new HashSet<string> { "38", "39", "40" });

    private static GuardResult Check(string message, MessageFacts facts) => MessageGuard.Check(message, facts);

    [Theory]
    [InlineData("מצאתי לך כמה אפשרויות שמתאימות למה שביקשת. רוצה לצמצם לפי צבע?")]
    [InlineData("הנה כמה זוגות נוחים להליכה, Classic Comfort נראה מתאים במיוחד.")]
    public void NaturalWordingPassesUnchanged(string message)
    {
        var result = Check(message, Facts(ResponseTypes.Recommendations, [Card(Classic, "matched", ["נוחות"], [])],
            new Dictionary<string, string> { ["feature"] = "נוחות" }));

        Assert.True(result.Accepted, result.Reason);
    }

    [Fact]
    public void ProductFromTheCatalogThatIsNotShownIsRejected() =>
        Assert.Equal(GuardReasons.UnshownProduct, Check("כדאי לך לראות גם את Northline Runner.", Facts(ResponseTypes.Recommendations, [Card(Classic)])).Reason);

    [Fact]
    public void InventedProductNameIsRejected() =>
        Assert.Equal(GuardReasons.UnknownName, Check("מומלץ במיוחד הדגם Aurora Glide.", Facts(ResponseTypes.Recommendations, [Card(Classic)])).Reason);

    [Fact]
    public void AttributeNotInTheShownProductsIsRejected() =>
        // "עמיד למים" קיים בקטלוג (Storm Boot) אבל לא בטקסט של המוצר המוצג ולא בבקשה.
        Assert.Equal(GuardReasons.UnsupportedAttribute, Check("הנעליים האלה עמידות למים ונוחות.", Facts(ResponseTypes.Recommendations, [Card(Classic)])).Reason);

    [Fact]
    public void QualityPromiseIsRejected() =>
        Assert.Equal(GuardReasons.UnsupportedPromise, Check("אלה הנעליים הכי טובות שיש.", Facts(ResponseTypes.Recommendations, [Card(Classic)])).Reason);

    [Theory]
    [InlineData("יש כאן זוג ב-199 בלבד.")]
    [InlineData("המחיר משתלם, פחות משלוש מאות שקל.")]
    public void PricesAndNumbersInProductRepliesAreRejected(string message) =>
        Assert.Equal(GuardReasons.NumberInProductReply, Check(message, Facts(ResponseTypes.Recommendations, [Card(Classic)])).Reason);

    // ---- מספרים לפי משמעות: מחיר/מידה חייבים להתאים לווריאנט של המוצר שעליו מדובר ----

    [Theory]
    [InlineData("Classic Comfort עולה ₪249 והוא זמין במידה 38.")]
    [InlineData("הזוג הזה במחיר 249 שקל, במידה 38.")]
    public void ProductDetailsMayStateTheVerifiedPriceAndSize(string message) =>
        Assert.True(Check(message, Facts(ResponseTypes.ProductDetails, [Card(Classic)])).Accepted);

    [Theory]
    [InlineData("Classic Comfort עולה ₪199.")]          // מחיר שלא קיים בכרטיס
    [InlineData("Classic Comfort זמין במידה 41.")]      // מידה שלא קיימת בכרטיס
    [InlineData("נותרו 2 יחידות בלבד מהדגם הזה.")]      // כמות - לא מוצגת בממשק ולא נאמרה על ידי הלקוחה
    public void NumbersThatDoNotMatchTheCardAreRejected(string message) =>
        Assert.Equal(GuardReasons.NumberInProductReply, Check(message, Facts(ResponseTypes.ProductDetails, [Card(Classic)])).Reason);

    [Fact]
    public void PriceOfAnotherShownProductIsRejected()
    {
        var facts = Facts(ResponseTypes.Recommendations, [Card(Classic, price: 249m), Card(Runner, price: 329m)]);

        Assert.Equal(GuardReasons.NumberInProductReply, Check("Classic Comfort ב-329 ₪ הוא בחירה טובה.", facts).Reason);
        Assert.True(Check("Classic Comfort ב-249 ₪ הוא בחירה טובה.", facts).Accepted);
    }

    [Fact]
    public void EchoingTheCustomersBudgetIsAllowed()
    {
        var facts = Facts(ResponseTypes.Recommendations, [Card(Classic)], user: "נעליים עד 300 שקל",
            filters: new SearchFilters { Category = "shoes", MaxPrice = 300 });

        Assert.True(Check("הנה נעליים שמתאימות לתקציב של עד 300 שקל.", facts).Accepted);
    }

    [Fact]
    public void ClaimingAFullMatchForAPartialResultIsRejected()
    {
        var facts = Facts(ResponseTypes.Alternatives, [Card(Classic, "partial", ["נוחות"], ["קלות"])],
            new Dictionary<string, string> { ["feature"] = "נוחות", ["style"] = "קלות" });

        Assert.Equal(GuardReasons.UnsupportedPreferenceClaim, Check("מצאתי נעליים נוחות וקלות בדיוק כמו שרצית.", facts).Reason);
        // ניסוח עם הסתייגות על ההעדפה שלא אומתה - עובר.
        Assert.True(Check("יש אפשרות שנראית נוחה, אבל לגבי הקלות אין לי מספיק מידע בתיאור.", facts).Accepted);
    }

    [Theory]
    [InlineData("לא מצאתי מוצרים מתאימים.")]
    [InlineData("לצערי אין תוצאות לבקשה הזו.")]
    public void SayingNothingWasFoundWhileShowingProductsIsRejected(string message) =>
        Assert.Equal(GuardReasons.ContradictsResults, Check(message, Facts(ResponseTypes.Recommendations, [Card(Classic)])).Reason);

    [Fact]
    public void ClaimingResultsWhenThereAreNoneIsRejected() =>
        Assert.Equal(GuardReasons.ContradictsResults, Check("מצאתי לך משהו יפה!", Facts(ResponseTypes.NoMatches, [])).Reason);

    [Fact]
    public void NoMatchesWordingCanSuggestHowToContinue() =>
        Assert.True(Check("לא מצאתי כרגע מוצר שעונה על כל הדרישות. תרצי שננסה להרחיב את התקציב?", Facts(ResponseTypes.NoMatches, [])).Accepted);

    [Fact]
    public void GradeDowngradeOrDroppedProductsForceFallback()
    {
        Assert.Equal(GuardReasons.GradeDowngraded, Check("הנה אפשרויות טובות.", Facts(ResponseTypes.Recommendations, [Card(Classic)], downgraded: true)).Reason);
        Assert.Equal(GuardReasons.ResultsChanged, Check("הנה אפשרויות טובות.", Facts(ResponseTypes.Recommendations, [Card(Classic)], changed: true)).Reason);
    }

    [Fact]
    public void ClarificationMayMentionSizes()
    {
        var facts = Facts(ResponseTypes.Clarification, [], user: "נעליים במידה 38");
        Assert.True(Check("במידה 38 או 39?", facts).Accepted);
        // מספר שאינו מהבקשה, מהמסננים או מהמידות בקטלוג - נפסל.
        Assert.Equal(GuardReasons.UnknownNumber, Check("עד 250 שקל?", facts).Reason);
    }

    [Theory]
    [InlineData(ResponseTypes.Conversational, "בשמחה! אם תרצי, אפשר להמשיך לחפש.")]
    [InlineData(ResponseTypes.Conversational, "שלום! איך אפשר לעזור היום?")]
    [InlineData(ResponseTypes.OutOfScope, "אני יכולה לעזור בעיקר בחיפוש מוצרים בחנות. מה תרצי למצוא?")]
    [InlineData(ResponseTypes.Reset, "בשמחה! נתחיל מחדש. מה מחפשים?")]
    public void ConversationalRepliesPass(string type, string message) =>
        Assert.True(Check(message, Facts(type, [])).Accepted);

    [Fact]
    public void ClaimingPartOfAnUnverifiedPreferenceIsRejected()
    {
        // קבלת v7: "נוחות וקלות" לא אומתה באף מוצר, והטקסט טען "נוחות וקלילות".
        var facts = Facts(ResponseTypes.Alternatives, [Card(Classic, "unverified", [], ["נוחות וקלות"])],
            new Dictionary<string, string> { ["feature"] = "נוחות וקלות" });

        Assert.Equal(GuardReasons.UnsupportedPreferenceClaim, Check("מצאתי נעליים נוחות וקלילות שמתאימות בדיוק.", facts).Reason);
        Assert.True(Check("מצאתי כמה נעליים, אבל לגבי נוחות וקלות אין לי מספיק מידע בתיאור.", facts).Accepted);
        Assert.True(Check("הנה כמה זוגות שאפשר לבדוק. רוצה לצמצם לפי צבע?", facts).Accepted);
    }

    [Fact]
    public void LimitationSynonymsOfAnUnverifiedPreferenceAreNotDetected()
    {
        // מגבלה מתועדת: "מחממים" במקום "חם" - בלי מילון מילים נרדפות השומר לא מזהה את הטענה.
        var facts = Facts(ResponseTypes.Alternatives, [Card(Classic, "unverified", [], ["חם"])], new Dictionary<string, string> { ["feature"] = "חם" });

        Assert.True(Check("מצאתי מעילים מחממים שאפשר לבדוק.", facts).Accepted);
    }

    [Theory]
    [InlineData("", GuardReasons.Empty)]
    [InlineData("   ", GuardReasons.Empty)]
    [InlineData("<b>שלום</b>", GuardReasons.Markup)]
    [InlineData("פרטים ב-https://example.com", GuardReasons.Markup)]
    public void EmptyMarkupAndLinksAreRejected(string message, string reason) =>
        Assert.Equal(reason, Check(message, Facts(ResponseTypes.Conversational, [])).Reason);

    [Fact]
    public void OverlongMessageIsRejected() =>
        Assert.Equal(GuardReasons.TooLong, Check(new string('א', MessageGuard.MaxChars + 1), Facts(ResponseTypes.Conversational, [])).Reason);
}
