using System.Net;
using System.Text.Json;
using SmartShop.Api.Agent;
using SmartShop.Api.Chat;
using Xunit;

namespace SmartShop.Api.IntegrationTests;

/// <summary>
/// ניסוח שיחתי מקצה לקצה: הטקסט של "המודל המתוסרט" מוצג כשהוא עובר את השומר (messageSource=model),
/// ובכל כשל מוחלף ב-Fallback - בלי לאבד את המוצרים המאומתים ובלי לשנות את מצב השיחה.
/// </summary>
public sealed partial class ChatFlowTests
{
    private const string Label = "[מצב בדיקה – מודל דטרמיניסטי] ";

    [Fact]
    public async Task ValidModelWordingIsShownAsIs()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        var (status, body) = await AnswerAsync(app, session, "נעליים", Shoes, "מצאתי לך כמה אפשרויות נחמדות. רוצה לצמצם לפי צבע או מידה?");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("model", body.GetProperty("messageSource").GetString());
        Assert.Equal(Label + "מצאתי לך כמה אפשרויות נחמדות. רוצה לצמצם לפי צבע או מידה?", body.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("יש כאן זוג מעולה ב-₪99 בלבד!")]       // מחיר מומצא
    [InlineData("לא מצאתי מוצרים מתאימים.")]           // סתירה לתוצאות
    [InlineData("כדאי לבדוק גם את Aurora Glide.")]     // מוצר מומצא
    [InlineData("")]                                   // הודעה ריקה
    public async Task RejectedWordingFallsBackWithoutLosingResults(string message)
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        var (status, body) = await AnswerAsync(app, session, "נעליים", Shoes, message);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("fallback", body.GetProperty("messageSource").GetString());
        Assert.Equal(5, ProductIds(body).Count);
        Assert.Equal(5, (await ShownAsync(session)).Shown.Count);
    }

    [Fact]
    public async Task DowngradeDuringFinalValidationForcesFallback()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        app.Script = async (request, tools) =>
        {
            var search = await tools.SearchAsync(request.RunId, [Set("category", "shoes", "נעליים"), Set("preference.feature", "נוחות", "נוחות")], 10, default);
            var classic = search.Results.Single(item => item.Name == "Classic Comfort");
            Assert.Equal(PreferenceMatches.Matched, classic.ExpectedMatch);   // בזמן החיפוש: הטקסט שלו תומך בנוחות
            // אבל המודל מצרף ציטוט שלא מוכיח נוחות - באימות הסופי הדרגה יורדת ל-unverified.
            return Decision(ResponseTypes.Recommendations, recommended: [classic.Variants[0].VariantId], message: "מצאתי נעל נוחה במיוחד בשבילך.")
                with { RecommendationEvidence = [new(classic.Variants[0].VariantId, "עור", "preference.feature")] };
        };
        var (status, body) = await app.ChatAsync(session, "נעליים נוחות");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("fallback", body.GetProperty("messageSource").GetString());
        var card = Assert.Single(body.GetProperty("alternatives").EnumerateArray());
        Assert.Equal("unverified", card.GetProperty("preferenceMatch").GetString());
    }

    [Theory]
    [InlineData("תודה רבה!", "בשמחה! אם תרצי, נמשיך לחפש.")]
    [InlineData("שלום", "שלום! מה תרצי לחפש היום?")]
    public async Task GreetingsAndThanksUseModelWordingWithoutTouchingResults(string user, string reply)
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        await PageAsync(app, session, "נעליים", Shoes, null, null, limit: 3);

        app.Script = (_, _) => Task.FromResult(Decision(ResponseTypes.Conversational, message: reply));
        var (status, body) = await app.ChatAsync(session, user);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("conversational", body.GetProperty("responseType").GetString());
        Assert.Equal(Label + reply, body.GetProperty("message").GetString());
        Assert.Empty(ProductIds(body));
        // התוצאות הקודמות נשמרות - "מוצר 2" עדיין מתייחס לרשימה האחרונה.
        Assert.Equal(3, (await app.GetSessionAsync(session)).GetProperty("lastResults").GetArrayLength());
    }

    [Fact]
    public async Task OutOfScopeUsesModelWording()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        app.Script = (_, _) => Task.FromResult(Decision(ResponseTypes.OutOfScope, message: "אני כאן בעיקר בשביל קניות בחנות. מה תרצי למצוא?"));

        var (_, body) = await app.ChatAsync(session, "מה מזג האוויר?");

        Assert.Equal("model", body.GetProperty("messageSource").GetString());
        Assert.EndsWith("מה תרצי למצוא?", body.GetProperty("message").GetString());
    }

    [Fact]
    public async Task ClarificationMayAskBetweenSizes()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        app.Script = (_, _) => Task.FromResult(Decision(ResponseTypes.Clarification, message: "התכוונת למידה 38 או 39?"));

        var (_, body) = await app.ChatAsync(session, "נעליים במידה 38 או משהו כזה");

        Assert.Equal("model", body.GetProperty("messageSource").GetString());
        Assert.Equal("התכוונת למידה 38 או 39?", body.GetProperty("clarification").GetProperty("question").GetString());
    }

    [Fact]
    public async Task ExhaustedPagingUsesModelWordingAndReportsTheSummary()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        await PageAsync(app, session, "נעליים", Shoes, null, null, limit: 10);
        var total = await TotalShoesAsync();
        while ((await ShownAsync(session)).Shown.Count < total)
        {
            await PageAsync(app, session, "עוד", [], SearchIntents.More, "עוד", limit: 10);
        }

        app.Script = async (request, tools) =>
        {
            await tools.SearchAsync(request.RunId, [], 10, default, SearchIntents.More, "עוד");
            return Decision(ResponseTypes.NoMatches, message: "זהו, ראית כבר את כל האפשרויות בחיפוש הזה. רוצה לנסות סגנון אחר?");
        };
        var (_, body) = await app.ChatAsync(session, "עוד");

        Assert.Equal("model", body.GetProperty("messageSource").GetString());
        var summary = body.GetProperty("resultSummary");
        Assert.Equal(total, summary.GetProperty("shown").GetInt32());
        Assert.False(summary.GetProperty("hasMore").GetBoolean());
    }

    [Fact]
    public async Task ClearingPreferencesWithModelWording()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        await PageAsync(app, session, "נעליים נוחות", [Set("category", "shoes", "נעליים"), Set("preference.feature", "נוחות", "נוחות")], null, null, limit: 3);

        app.Script = async (request, tools) =>
        {
            var search = await tools.SearchAsync(request.RunId, [], 3, default, SearchIntents.ClearPreferences, "בלי העדפות");
            return Decision(ResponseTypes.Recommendations, recommended: search.Results.Select(item => item.Variants[0].VariantId),
                message: "בסדר, הורדתי את ההעדפות. הנה נעליים מכל הסוגים.");
        };
        var (_, body) = await app.ChatAsync(session, "בלי העדפות");

        Assert.Empty(body.GetProperty("appliedPreferences").EnumerateObject());
        Assert.Equal("model", body.GetProperty("messageSource").GetString());
    }

    private async Task<(HttpStatusCode, JsonElement)> AnswerAsync(ChatApp app, SessionHandle session, string user, FilterChange[] changes, string message)
    {
        app.Script = async (request, tools) =>
        {
            var search = await tools.SearchAsync(request.RunId, changes, 5, default);
            return Decision(ResponseTypes.Recommendations, recommended: search.Results.Select(item => item.Variants[0].VariantId), message: message);
        };
        return await app.ChatAsync(session, user);
    }
}
