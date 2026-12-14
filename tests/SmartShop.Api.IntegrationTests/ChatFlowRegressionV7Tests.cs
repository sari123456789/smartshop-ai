using System.Net;
using System.Text.Json;
using SmartShop.Api.Agent;
using SmartShop.Api.Chat;
using Xunit;

namespace SmartShop.Api.IntegrationTests;

/// <summary>
/// רגרסיה לתקלות שנמצאו בקבלת v6 מול Gemini (חלק ח׳ בדוח):
/// קטגוריה בלי ראיה, חיפוש בלי סוג מוצר, מונה עימוד מצטבר אחרי חיפוש חוזר, ואיפוס מפורש שלא בוצע כי לא נקרא כלי.
/// </summary>
public sealed partial class ChatFlowTests
{
    [Fact]
    public async Task ColorWithoutAProductTypeDoesNotSearchTheWholeCatalog()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        app.Script = async (request, tools) =>
        {
            var search = await tools.SearchAsync(request.RunId, [Set("color", "black", "שחור")], 5, default);
            Assert.Equal("needs_clarification", search.Status);
            Assert.Equal(SearchReasons.MissingCategory, search.Reason);
            Assert.Empty(search.Results);
            return Decision(ResponseTypes.Clarification, message: "איזה סוג מוצר תרצי בשחור?");
        };
        var (status, _) = await app.ChatAsync(session, "משהו שחור");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(JsonValueKind.Null, (await app.GetSessionAsync(session)).GetProperty("appliedFilters").GetProperty("color").ValueKind);
    }

    [Fact]
    public async Task CategoryWithoutEvidenceForItIsRejected() // "כל הקטלוג" -> המודל בחר נעליים
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        app.Script = async (request, tools) =>
        {
            var search = await tools.SearchAsync(request.RunId, [Set("category", "shoes", "כל הקטלוג")], 5, default);
            Assert.Equal("rejected", search.Status);
            Assert.Contains(search.Errors, error => error.StartsWith("[category_not_in_evidence]"));
            return Decision(ResponseTypes.Clarification, message: "איזה סוג מוצר תרצי לראות?");
        };
        await app.ChatAsync(session, "תראי לי את כל הקטלוג");

        Assert.Equal(JsonValueKind.Null, (await app.GetSessionAsync(session)).GetProperty("appliedFilters").GetProperty("category").ValueKind);
    }

    [Fact]
    public async Task RepeatingTheSameSearchRestartsThePageCounter() // "10 מתוך 10" ליד חמשת הראשונים
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        var (_, first) = await PageAsync(app, session, "נעליים", Shoes, null, null, limit: 5);
        var (_, more) = await PageAsync(app, session, "עוד", [], SearchIntents.More, "עוד", limit: 5);
        AssertSummary(more, 10, 10);

        // אותו חיפוש שוב, בלי "עוד": מוצג שוב העמוד הראשון - והמונה מתחיל ממנו.
        var (_, again) = await PageAsync(app, session, "תראי שוב את הנעליים", [Set("category", "shoes", "נעליים")], null, null, limit: 5);
        Assert.Equal(ProductIds(first), ProductIds(again));
        AssertSummary(again, 5, 10);
        Assert.Equal(5, (await ShownAsync(session)).Shown.Count);
    }

    [Fact]
    public async Task GeneralQuestionDoesNotTouchPagination()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        await PageAsync(app, session, "נעליים", Shoes, null, null, limit: 5);
        var before = await ShownAsync(session);

        app.Script = (_, _) => Task.FromResult(Decision(ResponseTypes.Conversational, message: "מלאי מוגבל הוא בין יחידה אחת לשלוש."));
        await app.ChatAsync(session, "מה זה מלאי מוגבל?");

        var after = await ShownAsync(session);
        Assert.Equal(before.Key, after.Key);
        Assert.Equal(before.Shown, after.Shown);
    }

    [Theory]
    [InlineData(ResponseTypes.Clarification)]
    [InlineData(ResponseTypes.Reset)]
    [InlineData(ResponseTypes.Conversational)]
    public async Task ExplicitResetIsAppliedEvenWithoutAToolCall(string responseType)
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        await PageAsync(app, session, "מעיל חם", [Set("category", "coats", "מעיל"), Set("preference.feature", "חם", "חם")], null, null, limit: 3);

        // המודל לא קורא לאף כלי (כמו C4.3 בקבלת v6) - C# מבצע את האיפוס בעצמו, כי הבקשה מפורשת.
        app.Script = (_, _) => Task.FromResult(Decision(responseType, message: "בשמחה, מתחילים מחדש. מה תרצי לחפש?"));
        var (status, body) = await app.ChatAsync(session, "בואי נתחיל חיפוש חדש");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(JsonValueKind.Null, body.GetProperty("appliedFilters").GetProperty("category").ValueKind);
        var state = await app.GetSessionAsync(session);
        Assert.Equal(JsonValueKind.Null, state.GetProperty("appliedFilters").GetProperty("category").ValueKind);
        Assert.Empty(state.GetProperty("preferences").EnumerateObject());
        Assert.Equal(0, state.GetProperty("lastResults").GetArrayLength());
        Assert.Null((await ShownAsync(session)).Key);
    }

    [Fact]
    public async Task NegatedResetRequestKeepsTheSearch()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        await PageAsync(app, session, "נעליים בשחור", [Set("category", "shoes", "נעליים"), Set("color", "black", "בשחור")], null, null, limit: 3);

        app.Script = (_, _) => Task.FromResult(Decision(ResponseTypes.Conversational, message: "בסדר, ממשיכים עם הנעליים השחורות."));
        await app.ChatAsync(session, "אני לא רוצה חיפוש חדש, רק לחשוב רגע");

        Assert.Equal("black", (await app.GetSessionAsync(session)).GetProperty("appliedFilters").GetProperty("color").GetString());
    }

    [Fact]
    public async Task NewConversationButtonResetsWithoutAToolCall()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        await PageAsync(app, session, "נעליים בשחור", [Set("category", "shoes", "נעליים"), Set("color", "black", "בשחור")], null, null, limit: 3);

        app.Script = (_, _) => Task.FromResult(Decision(ResponseTypes.Conversational, message: "התחלנו מחדש."));
        var (status, _) = await app.ChatAsync(session, "שלום", resetSession: true);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(JsonValueKind.Null, (await app.GetSessionAsync(session)).GetProperty("appliedFilters").GetProperty("category").ValueKind);
    }
}
