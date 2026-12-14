using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartShop.Api.Agent;
using SmartShop.Api.Chat;
using SmartShop.Api.Data;
using Xunit;

namespace SmartShop.Api.IntegrationTests;

/// <summary>
/// עימוד וכוונה מקצה לקצה דרך /api/chat, עם "מודל מתוסרט" (Script) שקורא לאותם כלים כמו ה-MCP.
/// היסטוריית "מה הוצג" נשמרת ב-Sessions (SearchKey + ShownProductIdsJson) ומתעדכנת רק אחרי אימות סופי.
/// </summary>
public sealed partial class ChatFlowTests
{
    private static readonly FilterChange[] Shoes = [Set("category", "shoes", "נעליים")];

    [Fact]
    public async Task ThreeConsecutivePagesNeverRepeatAProductUntilExhausted()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        var seen = new List<int>();

        var (_, first) = await PageAsync(app, session, "נעליים", Shoes, null, null, limit: 3);
        seen.AddRange(ProductIds(first));
        var total = await TotalShoesAsync();
        Assert.True(total >= 7, $"the seed needs at least 7 shoes for this test (found {total})");
        AssertSummary(first, 3, total);

        for (var page = 2; page <= 3; page++)
        {
            var (status, more) = await PageAsync(app, session, "תראי לי עוד", [], SearchIntents.More, "עוד", limit: 3);
            Assert.Equal(HttpStatusCode.OK, status);
            var ids = ProductIds(more);
            Assert.NotEmpty(ids);
            Assert.Empty(ids.Intersect(seen));
            seen.AddRange(ids);
            AssertSummary(more, seen.Count, total);
        }

        // ממשיכים עד הסוף: אחרי שהכול הוצג - "אין מוצרים נוספים", לא "אין התאמות".
        while (seen.Count < total)
        {
            var (_, more) = await PageAsync(app, session, "עוד", [], SearchIntents.More, "עוד", limit: 3);
            var ids = ProductIds(more);
            Assert.Empty(ids.Intersect(seen));
            seen.AddRange(ids);
        }
        var (_, exhausted) = await PageAsync(app, session, "עוד", [], SearchIntents.More, "עוד", limit: 3);
        Assert.Equal("no_matches", exhausted.GetProperty("responseType").GetString());
        Assert.Contains("אין מוצרים נוספים", exhausted.GetProperty("message").GetString());
        Assert.Equal(total, seen.Distinct().Count());
    }

    [Fact]
    public async Task ProductsFetchedButNotShownAreNotExcluded()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();

        // החיפוש מחזיר 5, אבל המודל מציג רק 2.
        IReadOnlyList<int> fetched = [];
        app.Script = async (request, tools) =>
        {
            var search = await tools.SearchAsync(request.RunId, Shoes, 5, default);
            fetched = search.Results.Select(item => item.ProductId).ToArray();
            return Decision(ResponseTypes.Recommendations, recommended: search.Results.Take(2).Select(item => item.Variants[0].VariantId));
        };
        await app.ChatAsync(session, "נעליים");

        var (_, more) = await PageAsync(app, session, "עוד", [], SearchIntents.More, "עוד", limit: 3);
        // המוצרים 3-5 שנשלפו ולא הוצגו - הם בדיוק העמוד הבא.
        Assert.Equal(fetched.Skip(2).Take(3), ProductIds(more));
        Assert.Equal(fetched.Take(2), (await ShownAsync(session)).Shown.Take(2));
    }

    [Fact]
    public async Task ChangingAFilterAfterSeveralPagesStartsAFreshHistory()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        await PageAsync(app, session, "נעליים", Shoes, null, null, limit: 3);
        await PageAsync(app, session, "עוד", [], SearchIntents.More, "עוד", limit: 3);
        var before = await ShownAsync(session);
        Assert.Equal(6, before.Shown.Count);

        var (_, refined) = await PageAsync(app, session, "לנשים", [Set("targetAudience", "women", "לנשים")], null, null, limit: 3);

        var after = await ShownAsync(session);
        Assert.NotEqual(before.Key, after.Key);
        // ההיסטוריה החדשה = רק מה שהוצג אחרי השינוי; מוצרים שהוצגו קודם מותרים שוב.
        Assert.Equal(ProductIds(refined).Order(), after.Shown.Order());
    }

    [Fact]
    public async Task AFailedTurnLeavesThePaginationHistoryUntouched()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        await PageAsync(app, session, "נעליים", Shoes, null, null, limit: 3);
        var before = await ShownAsync(session);

        // "עוד" מבוצע, אבל המודל ממציא מזהה - האימות נכשל, ושום דבר לא נשמר.
        app.Script = async (request, tools) =>
        {
            await tools.SearchAsync(request.RunId, [], 3, default, SearchIntents.More, "עוד");
            return Decision(ResponseTypes.Recommendations, recommended: [int.MaxValue]);
        };
        var (status, _) = await app.ChatAsync(session, "עוד");

        Assert.Equal(HttpStatusCode.BadGateway, status);
        var after = await ShownAsync(session);
        Assert.Equal(before.Key, after.Key);
        Assert.Equal(before.Shown, after.Shown);
    }

    [Fact]
    public async Task PaginationHistoryIsPerSession()
    {
        using var app = new ChatApp(fixture);
        var a = await app.CreateSessionAsync();
        var b = await app.CreateSessionAsync();
        var (_, firstA) = await PageAsync(app, a, "נעליים", Shoes, null, null, limit: 3);
        await PageAsync(app, a, "עוד", [], SearchIntents.More, "עוד", limit: 3);

        // סשן B: חיפוש זהה מתחיל מהעמוד הראשון, לא מושפע ממה ש-A ראתה.
        var (_, firstB) = await PageAsync(app, b, "נעליים", Shoes, null, null, limit: 3);
        Assert.Equal(ProductIds(firstA), ProductIds(firstB));
        Assert.Equal(3, (await ShownAsync(b)).Shown.Count);
    }

    [Fact]
    public async Task ModelRepeatingTheCategoryGetsAFullFirstPage() // תרחיש פרודקשן: "נעליים" החזיר מוצר אחד
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        await PageAsync(app, session, "נעליים", Shoes, null, null, limit: 5);

        // המודל שולח refine בלי שינויים; ההודעה היא רק שם הקטגוריה -> browse_all, בלי שום החרגה.
        var excluded = -1;
        app.Script = async (request, tools) =>
        {
            var search = await tools.SearchAsync(request.RunId, [], 5, default);
            excluded = search.ExcludedShown;
            Assert.Equal(SearchIntents.BrowseAll, search.Intent);
            return Decision(ResponseTypes.Recommendations, recommended: search.Results.Select(item => item.Variants[0].VariantId));
        };
        var (_, again) = await app.ChatAsync(session, "נעליים");

        Assert.Equal(0, excluded);
        Assert.Equal(5, ProductIds(again).Count);
    }

    [Fact]
    public async Task AskingForAllOfACategoryDropsPersistedPreferences() // תרחיש פרודקשן: העדפות "נדבקו" לחצאיות
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        await PageAsync(app, session, "חצאית אלגנטית",
            [Set("category", "skirts", "חצאית"), Set("preference.style", "אלגנטית", "אלגנטית")], null, null, limit: 3);

        var (_, all) = await PageAsync(app, session, "תראי לי את כל החצאיות", [], null, null, limit: 10);

        Assert.Empty(all.GetProperty("appliedPreferences").EnumerateObject());
        Assert.Equal("skirts", all.GetProperty("appliedFilters").GetProperty("category").GetString());
        Assert.All(all.GetProperty("products").EnumerateArray(), card => Assert.False(card.TryGetProperty("preferenceMatch", out var match) && match.ValueKind == JsonValueKind.String));
    }

    [Fact]
    public async Task ExplicitResetIgnoredByTheModelStillResets()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        await PageAsync(app, session, "נעליים", Shoes, null, null, limit: 3);

        // המודל "מתעלם": שולח refine ותשובת reset. C# מזהה את בקשת האיפוס המפורשת ומאשר אותה.
        app.Script = async (request, tools) =>
        {
            var search = await tools.SearchAsync(request.RunId, [], 3, default);
            Assert.Equal(SearchIntents.Reset, search.Intent);
            return Decision(ResponseTypes.Reset);
        };
        var (status, reset) = await app.ChatAsync(session, "בואי נתחיל חיפוש חדש");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("reset", reset.GetProperty("responseType").GetString());
        var shown = await ShownAsync(session);
        Assert.Null(shown.Key);
        Assert.Empty(shown.Shown);
    }

    [Fact]
    public async Task V4SessionWithoutHistoryStillPagesFromItsLastResults()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        var (_, first) = await PageAsync(app, session, "נעליים", Shoes, null, null, limit: 3);

        // מדמים סשן שנשמר ב-v4: אין SearchKey, ההיסטוריה היא ברירת המחדל של המיגרציה ('[]').
        await using (var db = new SmartShopDbContext(fixture.Options))
        {
            await db.ChatSessions.Where(item => item.Id == session.Id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.SearchKey, (string?)null).SetProperty(item => item.ShownProductIdsJson, "[]"));
        }

        var (status, more) = await PageAsync(app, session, "עוד", [], SearchIntents.More, "עוד", limit: 3);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Empty(ProductIds(more).Intersect(ProductIds(first)));
        Assert.NotNull((await ShownAsync(session)).Key);
    }

    private async Task<(HttpStatusCode Status, JsonElement Body)> PageAsync(ChatApp app, SessionHandle session, string message,
        FilterChange[] changes, string? intent, string? evidence, int limit)
    {
        app.Script = async (request, tools) =>
        {
            var search = await tools.SearchAsync(request.RunId, changes, limit, default, intent, evidence);
            Assert.True(search.Status == "ok", string.Join(" | ", search.Errors));
            return search.Results.Count == 0
                ? Decision(ResponseTypes.NoMatches)
                : Decision(ResponseTypes.Recommendations, recommended: search.Results.Select(item => item.Variants[0].VariantId));
        };
        return await app.ChatAsync(session, message);
    }

    // "X מתוך Y" מגיע כעובדה נפרדת (resultSummary) ולא כחלק מהטקסט השיחתי.
    private static void AssertSummary(JsonElement body, int shown, int total)
    {
        var summary = body.GetProperty("resultSummary");
        Assert.Equal(shown, summary.GetProperty("shown").GetInt32());
        Assert.Equal(total, summary.GetProperty("total").GetInt32());
        Assert.Equal(shown < total, summary.GetProperty("hasMore").GetBoolean());
    }

    private static List<int> ProductIds(JsonElement body) =>
        body.GetProperty("products").EnumerateArray().Concat(body.GetProperty("alternatives").EnumerateArray())
            .Select(card => card.GetProperty("productId").GetInt32()).ToList();

    private async Task<(string? Key, List<int> Shown)> ShownAsync(SessionHandle session)
    {
        await using var db = new SmartShopDbContext(fixture.Options);
        var row = await db.ChatSessions.AsNoTracking().SingleAsync(item => item.Id == session.Id);
        return (row.SearchKey, AgentJson.Deserialize<List<int>>(row.ShownProductIdsJson));
    }

    private async Task<int> TotalShoesAsync()
    {
        await using var db = new SmartShopDbContext(fixture.Options);
        return await db.Products.CountAsync(product => product.IsActive && product.Category.Slug == "shoes"
            && db.ProductVariants.Any(variant => variant.ProductId == product.Id && variant.IsActive && variant.StockQuantity > 0));
    }
}
