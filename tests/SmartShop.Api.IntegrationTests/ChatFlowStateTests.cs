using System.Net;
using System.Text.Json;
using SmartShop.Api.Agent;
using SmartShop.Api.Chat;
using SmartShop.Api.Mcp;
using Xunit;

namespace SmartShop.Api.IntegrationTests;

/// <summary>
/// ניהול מצב השיחה כשהמודל טועה או כשהבקשה אינה בקשת חיפוש. "המודל המתוסרט" מדמה את הטעויות שנראו מול Gemini:
/// חיפוש עם העדפה בלי סוג מוצר ("אבטיח"), קטגוריה שאינה בקטלוג, וחיפוש תקין שאחריו סוג תשובה אחר.
/// הכלל: מסננים והעדפות נשמרים רק ממצב שנבע מחיפוש שבוצע בפועל ושהתשובה הסופית נשענת עליו.
/// </summary>
public sealed partial class ChatFlowTests
{
    [Fact]
    public async Task RejectedSearchDoesNotChangeTheState()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        await PageAsync(app, session, "נעליים בשחור", [Set("category", "shoes", "נעליים"), Set("color", "black", "בשחור")], null, null, limit: 3);

        app.Script = async (request, tools) =>
        {
            var rejected = await tools.SearchAsync(request.RunId, [Set("color", "purple", "בסגול")], 3, default);
            Assert.Equal("rejected", rejected.Status);
            return Decision(ResponseTypes.Clarification, message: "איזה צבע התכוונת?");
        };
        await app.ChatAsync(session, "בסגול");

        var state = await app.GetSessionAsync(session);
        Assert.Equal("black", state.GetProperty("appliedFilters").GetProperty("color").GetString());
    }

    [Fact]
    public async Task ValidSearchWithoutResultsKeepsTheFilters()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        app.Script = async (request, tools) =>
        {
            var search = await tools.SearchAsync(request.RunId, [Set("category", "shoes", "נעליים"), Set("maxPrice", "10", "עד 10")], 5, default);
            Assert.Equal("ok", search.Status);
            Assert.Empty(search.Results);
            Assert.Equal(SearchReasons.NoMatches, search.Reason);
            return Decision(ResponseTypes.NoMatches, message: "לא מצאתי נעליים בתקציב הזה. נרחיב את התקציב?");
        };
        await app.ChatAsync(session, "נעליים עד 10 שקל");

        // חיפוש תקין שבוצע - המסננים נשמרים, כדי שהלקוחה תוכל להמשיך ולדייק אותם.
        var filters = (await app.GetSessionAsync(session)).GetProperty("appliedFilters");
        Assert.Equal("shoes", filters.GetProperty("category").GetString());
        Assert.Equal(10m, filters.GetProperty("maxPrice").GetDecimal());
    }

    [Theory]
    [InlineData("אבטיח", "אבטיח")]
    [InlineData("יש לכם מקרר?", "מקרר")]
    [InlineData("אני צריכה שלט מזל טוב", "שלט מזל טוב")]
    public async Task OutOfCatalogRequestInAnEmptySessionLeavesNoTrace(string message, string item)
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        app.Script = async (request, tools) =>
        {
            // המודל טועה ושולח את הפריט כהעדפה בלי סוג מוצר.
            var search = await tools.SearchAsync(request.RunId, [Set("preference.feature", item, item)], 5, default);
            Assert.Equal("needs_clarification", search.Status);
            Assert.Equal(SearchReasons.MissingCategory, search.Reason);
            Assert.Contains(search.AvailableCategories!, category => category.StartsWith("shoes (", StringComparison.Ordinal));
            Assert.Empty(search.Preferences);   // המצב לא השתנה גם בתוך התור
            return Decision(ResponseTypes.OutOfScope, message: "החנות שלנו מוכרת בגדים, נעליים ותיקים, כך שאת זה אין לנו. אשמח לעזור במשהו אחר!");
        };
        var (status, body) = await app.ChatAsync(session, message);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("model", body.GetProperty("messageSource").GetString());
        var state = await app.GetSessionAsync(session);
        Assert.Empty(state.GetProperty("preferences").EnumerateObject());
        Assert.Equal(JsonValueKind.Null, state.GetProperty("appliedFilters").GetProperty("category").ValueKind);
    }

    [Fact]
    public async Task UnknownCategoryIsReportedWithTheCatalogCategories()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        app.Script = async (request, tools) =>
        {
            var search = await tools.SearchAsync(request.RunId, [Set("category", "watermelon", "אבטיח")], 5, default);
            Assert.Equal("rejected", search.Status);
            Assert.Equal(SearchReasons.UnknownCategory, search.Reason);
            Assert.NotEmpty(search.AvailableCategories!);
            return Decision(ResponseTypes.OutOfScope, message: "אבטיח אין לנו, אבל יש בגדים, נעליים ותיקים.");
        };
        await app.ChatAsync(session, "כן תחפשי אבטיח");

        Assert.Empty((await app.GetSessionAsync(session)).GetProperty("preferences").EnumerateObject());
    }

    [Fact]
    public async Task OutOfCatalogRequestKeepsExistingFiltersAndPreferences()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        await PageAsync(app, session, "נעליים נוחות בשחור",
            [Set("category", "shoes", "נעליים"), Set("color", "black", "בשחור"), Set("preference.feature", "נוחות", "נוחות")], null, null, limit: 3);

        app.Script = async (request, tools) =>
        {
            // עם קטגוריה מאושרת, העדפה "אבטיח" נראית ל-C# כצמצום תקין של נעליים והחיפוש רץ -
            // אבל המודל מסיים ב-out_of_scope, ולכן מצב הביניים לא נשמר.
            var search = await tools.SearchAsync(request.RunId, [Set("preference.feature", "אבטיח", "אבטיח")], 3, default);
            Assert.Equal("ok", search.Status);
            return Decision(ResponseTypes.OutOfScope, message: "אבטיח אין לנו, אבל אפשר להמשיך עם הנעליים השחורות.");
        };
        await app.ChatAsync(session, "כן תחפשי אבטיח");

        var state = await app.GetSessionAsync(session);
        Assert.Equal("black", state.GetProperty("appliedFilters").GetProperty("color").GetString());
        Assert.Equal("נוחות", state.GetProperty("preferences").GetProperty("feature").GetString());
    }

    [Fact]
    public async Task RepeatedInsistenceOnAnOutOfCatalogItemNeverStoresIt()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        foreach (var message in new[] { "אבטיח", "כן תחפשי אבטיח", "אבטיח אמרתי", "סוג - אבטיח" })
        {
            app.Script = async (request, tools) =>
            {
                await tools.SearchAsync(request.RunId, [Set("preference.feature", "אבטיח", "אבטיח")], 3, default);
                return Decision(ResponseTypes.Clarification, message: "איזה סוג מוצר תרצי?");
            };
            var (status, _) = await app.ChatAsync(session, message);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Empty((await app.GetSessionAsync(session)).GetProperty("preferences").EnumerateObject());
        }
    }

    [Fact]
    public async Task ShirtWithAWatermelonPrintIsALegitimateSearch()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        var (status, body) = await PageAsync(app, session, "חולצה עם הדפס אבטיח",
            [Set("category", "shirts", "חולצה"), Set("preference.style", "הדפס אבטיח", "הדפס אבטיח")], null, null, limit: 5);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("shirts", body.GetProperty("appliedFilters").GetProperty("category").GetString());
        var state = await app.GetSessionAsync(session);
        Assert.Equal("הדפס אבטיח", state.GetProperty("preferences").GetProperty("style").GetString());
        // אין בקטלוג חולצה עם הדפס כזה: התוצאות מוצגות כחלופות ללא ראיה, לא כהתאמה.
        Assert.All(body.GetProperty("alternatives").EnumerateArray(), card => Assert.Equal("unverified", card.GetProperty("preferenceMatch").GetString()));
    }

    [Fact]
    public async Task LegitimateSearchWorksAfterAnOutOfCatalogRequest()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        app.Script = async (request, tools) =>
        {
            await tools.SearchAsync(request.RunId, [Set("preference.feature", "אבטיח", "אבטיח")], 3, default);
            return Decision(ResponseTypes.OutOfScope, message: "את זה אין לנו בחנות.");
        };
        await app.ChatAsync(session, "אבטיח");

        var (status, body) = await PageAsync(app, session, "אז נעליים לבנות", [Set("category", "shoes", "נעליים"), Set("color", "white", "לבנות")], null, null, limit: 3);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Empty(body.GetProperty("appliedPreferences").EnumerateObject());
        Assert.Equal("white", body.GetProperty("appliedFilters").GetProperty("color").GetString());
    }

    [Fact]
    public async Task ClarificationAfterAValidSearchKeepsTheContext()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        app.Script = async (request, tools) =>
        {
            await tools.SearchAsync(request.RunId, [Set("category", "shoes", "נעליים")], 3, default);
            return Decision(ResponseTypes.Clarification, message: "באיזו מידה?");
        };
        await app.ChatAsync(session, "נעליים");

        // החיפוש רץ בפועל, ולכן הקטגוריה נשמרת למרות שהתשובה היא הבהרה.
        Assert.Equal("shoes", (await app.GetSessionAsync(session)).GetProperty("appliedFilters").GetProperty("category").GetString());

        var (_, body) = await PageAsync(app, session, "38", [Set("size", "38", "38")], null, null, limit: 3);
        var filters = body.GetProperty("appliedFilters");
        Assert.Equal("shoes", filters.GetProperty("category").GetString());
        Assert.Equal("38", filters.GetProperty("size").GetString());
    }

    [Fact]
    public async Task WrongResponseTypeAfterAValidSearchDoesNotStoreIntermediateState()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        app.Script = async (request, tools) =>
        {
            var search = await tools.SearchAsync(request.RunId, [Set("category", "shoes", "נעליים"), Set("color", "black", "שחורות")], 3, default);
            Assert.Equal("ok", search.Status);
            return Decision(ResponseTypes.Conversational, message: "בשמחה! ספרי לי עוד.");
        };
        var (_, body) = await app.ChatAsync(session, "תודה, נעליים שחורות זה רעיון");

        Assert.Equal(JsonValueKind.Null, body.GetProperty("appliedFilters").GetProperty("category").ValueKind);
        Assert.Equal(JsonValueKind.Null, (await app.GetSessionAsync(session)).GetProperty("appliedFilters").GetProperty("category").ValueKind);
    }

    [Fact]
    public async Task AlternativesShowOneCardPerProductWithTheOtherVariants()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        app.Script = async (request, tools) =>
        {
            await tools.SearchAsync(request.RunId, InitialChanges, 10, default);
            var alternatives = await tools.FindAlternativesAsync(request.RunId, "color", default);
            return Decision(ResponseTypes.Alternatives, alternative: alternatives.Alternatives.Select(item => item.Variant.VariantId));
        };
        var (status, body) = await app.ChatAsync(session, InitialMessage);

        Assert.Equal(HttpStatusCode.OK, status);
        var cards = body.GetProperty("alternatives").EnumerateArray().ToArray();
        var productIds = cards.Select(card => card.GetProperty("productId").GetInt32()).ToArray();
        Assert.Equal(productIds.Length, productIds.Distinct().Count());
        Assert.Contains(cards, card => card.TryGetProperty("otherOptions", out var options) && options.ValueKind == JsonValueKind.Array && options.GetArrayLength() > 0);
        Assert.Equal(Enumerable.Range(1, cards.Length), cards.Select(card => card.GetProperty("position").GetInt32()));
    }

    [Fact]
    public async Task ToolResultsCarryTheRealStockDefinition()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        AgentSearchResult? result = null;
        app.Script = async (request, tools) =>
        {
            result = await tools.SearchAsync(request.RunId, [Set("category", "shoes", "נעליים")], 10, default);
            return Decision(ResponseTypes.NoMatches);
        };
        await app.ChatAsync(session, "נעליים");

        Assert.All(result!.Results.SelectMany(item => item.Variants), variant => Assert.Equal(StockLevels.Of(variant.StockQuantity), variant.Availability));
        Assert.Contains(result.Results.SelectMany(item => item.Variants), variant => variant.Availability == "low_stock");
    }
}
