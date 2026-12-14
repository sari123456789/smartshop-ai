using System.Net;
using System.Text.Json;
using SmartShop.Api.Agent;
using SmartShop.Api.Chat;
using Xunit;

namespace SmartShop.Api.IntegrationTests;

/// <summary>
/// נקודות ממוקדות לפני v7: התאוששות ממזהים לא מורשים, שאלות כלליות שמזכירות קטגוריה, ואיפוס במשפטים מורכבים.
/// </summary>
public sealed partial class ChatFlowTests
{
    [Fact]
    public async Task RecoveredIdsAreFullyRevalidatedAndTheModelTextIsNotShown()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        app.Script = async (request, tools) =>
        {
            var search = await tools.SearchAsync(request.RunId, Shoes, 5, default);
            // ה-AI service דיווח שהסיר מזהים לא מורשים: המוצרים שנותרו מאומתים כרגיל, הטקסט לא מוצג.
            return Decision(ResponseTypes.Recommendations, recommended: search.Results.Take(2).Select(item => item.Variants[0].VariantId),
                message: "הנה הדגם המיוחד שחיפשת!") with { IdsRecovered = "dropped" };
        };
        var (status, body) = await app.ChatAsync(session, "נעליים");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("fallback", body.GetProperty("messageSource").GetString());
        Assert.Equal(2, ProductIds(body).Count);
        Assert.DoesNotContain("הדגם המיוחד", body.GetProperty("message").GetString());
    }

    [Fact]
    public async Task RecoveryNeverBypassesTheCSharpValidation()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        app.Script = async (request, tools) =>
        {
            await tools.SearchAsync(request.RunId, Shoes, 5, default);
            // גם אם Python מסמן התאוששות, מזהה שלא הוחזר בקבלה של התור נדחה ב-C#.
            return Decision(ResponseTypes.Recommendations, recommended: [int.MaxValue]) with { IdsRecovered = "substituted" };
        };
        var (status, _) = await app.ChatAsync(session, "נעליים");

        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.Equal(0, (await app.GetSessionAsync(session)).GetProperty("version").GetInt32());
    }

    // ---- שאלה כללית שמזכירה קטגוריה ----

    [Theory]
    [InlineData("למה אתם מוכרים חולצות?")]
    [InlineData("מה ההבדל בין חולצות למעילים?")]
    public async Task GeneralQuestionNamingACategoryDoesNotChangeTheSearch(string message)
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        await PageAsync(app, session, "נעליים בשחור", [Set("category", "shoes", "נעליים"), Set("color", "black", "בשחור")], null, null, limit: 3);

        // גם אם המודל הריץ חיפוש בדרך (הראיה "חולצות" תקינה מבחינה מילולית), תשובה שיחתית לא שומרת אותו.
        app.Script = async (request, tools) =>
        {
            await tools.SearchAsync(request.RunId, [Set("category", "shirts", "חולצות")], 3, default);
            return Decision(ResponseTypes.Conversational, message: "יש אצלנו כמה סוגי מוצרים, וכל אחד מתאים למשהו אחר.");
        };
        await app.ChatAsync(session, message);

        var filters = (await app.GetSessionAsync(session)).GetProperty("appliedFilters");
        Assert.Equal("shoes", filters.GetProperty("category").GetString());
        Assert.Equal("black", filters.GetProperty("color").GetString());
    }

    [Fact]
    public async Task LimitationAGeneralQuestionAnsweredWithProductsIsTreatedAsASearch()
    {
        // מגבלה מתועדת: C# לא יכול להבחין לבד בין "למה אתם מוכרים חולצות?" לבין בקשת חיפוש -
        // הראיה מזכירה חולצות בחיוב. אם המודל בוחר להציג מוצרים, זה חיפוש לכל דבר והמצב נשמר.
        // ההגנה כאן היא ההוראות (סעיף ה) ולא האכיפה הדטרמיניסטית.
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        var (_, body) = await PageAsync(app, session, "למה אתם מוכרים חולצות?", [Set("category", "shirts", "חולצות")], null, null, limit: 3);

        Assert.Equal("shirts", body.GetProperty("appliedFilters").GetProperty("category").GetString());
    }

    // ---- איפוס במשפטים מורכבים ----

    [Fact]
    public async Task ResetFollowedByANewSearchInTheSameSentence()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        await PageAsync(app, session, "חצאית אלגנטית", [Set("category", "skirts", "חצאית"), Set("preference.style", "אלגנטית", "אלגנטית")], null, null, limit: 3);

        // המודל שלח refine; C# מזהה את בקשת האיפוס המפורשת, מאפס, ואז מחיל את החיפוש החדש.
        var (status, body) = await PageAsync(app, session, "בואי נתחיל מחדש ונחפש נעליים לבנות",
            [Set("category", "shoes", "נעליים"), Set("color", "white", "לבנות")], null, null, limit: 3);

        Assert.Equal(HttpStatusCode.OK, status);
        var filters = body.GetProperty("appliedFilters");
        Assert.Equal("shoes", filters.GetProperty("category").GetString());
        Assert.Equal("white", filters.GetProperty("color").GetString());
        Assert.Empty(body.GetProperty("appliedPreferences").EnumerateObject());
    }

    [Fact]
    public async Task NegatedRestartDoesNotReset()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        await PageAsync(app, session, "נעליים בשחור", [Set("category", "shoes", "נעליים"), Set("color", "black", "בשחור")], null, null, limit: 3);

        app.Script = (_, _) => Task.FromResult(Decision(ResponseTypes.Clarification, message: "בסדר. מה לשנות?"));
        await app.ChatAsync(session, "לא רוצה להתחיל מחדש");

        Assert.Equal("black", (await app.GetSessionAsync(session)).GetProperty("appliedFilters").GetProperty("color").GetString());
    }
}
