using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmartShop.Api.Agent;
using SmartShop.Api.Chat;
using SmartShop.Api.Data;
using SmartShop.Api.Models;
using Xunit;

namespace SmartShop.Api.IntegrationTests;

/// <summary>
/// C# authority tests. A scripted IAiClient plays the role of the Python agent: it calls the same
/// AgentToolService the MCP tools use, bound to the RunId it received, then returns a provisional decision.
/// These tests verify state, provenance and validation, not language understanding.
/// </summary>
public sealed partial class ChatFlowTests(CatalogDatabaseFixture fixture) : IClassFixture<CatalogDatabaseFixture>
{
    private const string InitialMessage = "אני מחפשת נעליים לבנות במידה 38 עד 300 שקל";

    private static readonly FilterChange[] InitialChanges =
    [
        Set("category", "shoes", "נעליים"),
        Set("color", "white", "לבנות"),
        Set("size", "38", "מידה 38"),
        Set("maxPrice", "300", "עד 300")
    ];

    [Fact]
    public async Task SearchAndFollowUpPersistApprovedFiltersAcrossTurns()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();

        app.Script = async (request, tools) =>
        {
            var search = await tools.SearchAsync(request.RunId, InitialChanges, 10, default);
            return Decision(ResponseTypes.Recommendations, recommended: search.Results.Select(item => item.Variants[0].VariantId).Take(3));
        };
        var (status, first) = await app.ChatAsync(session, InitialMessage);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("recommendations", first.GetProperty("responseType").GetString());
        Assert.Equal("mock", first.GetProperty("aiMode").GetString());
        Assert.StartsWith("[מצב בדיקה", first.GetProperty("message").GetString());
        var products = first.GetProperty("products").EnumerateArray().ToArray();
        Assert.NotEmpty(products);
        Assert.All(products, card =>
        {
            Assert.Equal("לבן", card.GetProperty("color").GetString());
            Assert.Equal("38", card.GetProperty("size").GetString());
            Assert.True(card.GetProperty("price").GetDecimal() <= 300m);
        });
        Assert.Equal(Enumerable.Range(1, products.Length), products.Select(card => card.GetProperty("position").GetInt32()));

        app.Script = async (request, tools) =>
        {
            Assert.Equal("white", request.Context.ApprovedFilters.Color);
            Assert.Equal(products.Length, request.Context.PreviousResults.Count);
            await tools.SearchAsync(request.RunId, [Set("color", "black", "בשחור")], 10, default);
            return Decision(ResponseTypes.NoMatches);
        };
        var (followStatus, follow) = await app.ChatAsync(session, "ובשחור?");

        Assert.Equal(HttpStatusCode.OK, followStatus);
        var filters = follow.GetProperty("appliedFilters");
        Assert.Equal("black", filters.GetProperty("color").GetString());
        Assert.Equal("38", filters.GetProperty("size").GetString());
        Assert.Equal(300m, filters.GetProperty("maxPrice").GetDecimal());

        var state = await app.GetSessionAsync(session);
        Assert.Equal(2, state.GetProperty("version").GetInt32());
        Assert.Equal(4, state.GetProperty("messages").GetArrayLength());
        Assert.Equal(0, state.GetProperty("lastResults").GetArrayLength());
    }

    [Fact]
    public async Task ProductDetailsAreResolvedFromTheTrustedPosition()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        app.Script = async (request, tools) =>
        {
            var search = await tools.SearchAsync(request.RunId, InitialChanges, 10, default);
            return Decision(ResponseTypes.Recommendations, recommended: search.Results.Select(item => item.Variants[0].VariantId).Take(2));
        };
        var (_, first) = await app.ChatAsync(session, InitialMessage);
        var second = first.GetProperty("products")[1];

        app.Script = async (request, tools) =>
        {
            var details = await tools.GetDetailsAsync(request.RunId, 2, default);
            return Decision(ResponseTypes.ProductDetails, referenced: [details.Variant!.Id]);
        };
        var (status, response) = await app.ChatAsync(session, "ספרי לי על מוצר 2");

        Assert.Equal(HttpStatusCode.OK, status);
        var card = Assert.Single(response.GetProperty("products").EnumerateArray());
        Assert.Equal(second.GetProperty("variantId").GetInt32(), card.GetProperty("variantId").GetInt32());
        Assert.Equal(2, card.GetProperty("position").GetInt32());
        // Details do not replace the list the user is referring to.
        Assert.Equal(2, (await app.GetSessionAsync(session)).GetProperty("lastResults").GetArrayLength());
    }

    [Fact]
    public async Task InventedVariantIdIsRejectedAndNothingIsCommitted()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        app.Script = async (request, tools) =>
        {
            await tools.SearchAsync(request.RunId, InitialChanges, 10, default);
            return Decision(ResponseTypes.Recommendations, recommended: [int.MaxValue]);
        };

        var (status, response) = await app.ChatAsync(session, InitialMessage);

        Assert.Equal(HttpStatusCode.BadGateway, status);
        Assert.Equal("validation_failed", response.GetProperty("error").GetProperty("code").GetString());
        await AssertUncommittedAsync(app, session);
    }

    [Fact]
    public async Task FailedAgentExecutionDoesNotCommitPartialFilters()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        app.FullScript = async (request, tools) =>
        {
            // Working filters change inside the run, then the model call fails.
            await tools.SearchAsync(request.RunId, InitialChanges, 10, default);
            return new AiCallResult(null, "model_unavailable", "vertex");
        };

        var (status, response) = await app.ChatAsync(session, InitialMessage);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, status);
        Assert.Equal("model_unavailable", response.GetProperty("error").GetProperty("code").GetString());
        Assert.Equal("vertex", response.GetProperty("aiMode").GetString());
        await AssertUncommittedAsync(app, session);
    }

    [Fact]
    public async Task PreviouslyValidResultsAreRejectedAfterFiltersChange()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        app.Script = async (request, tools) =>
        {
            var white = await tools.SearchAsync(request.RunId, InitialChanges, 10, default);
            Assert.NotEmpty(white.Results);
            // שינוי מסנן נוסף באותו תור (מידה אחרת) הופך את התוצאות הראשונות לישנות.
            await tools.SearchAsync(request.RunId, [Set("size", "39", "במידה 39")], 10, default);
            return Decision(ResponseTypes.Recommendations, recommended: white.Results.SelectMany(item => item.Variants).Select(variant => variant.VariantId));
        };

        var (status, _) = await app.ChatAsync(session, InitialMessage + " או במידה 39");

        Assert.Equal(HttpStatusCode.BadGateway, status);
        await AssertUncommittedAsync(app, session);
    }

    [Fact]
    public async Task AlternativesKeepTheirProvenanceAndCannotBePresentedAsExactMatches()
    {
        const string message = "נעליים לבנות במידה 38 עד 200 שקל";
        FilterChange[] changes = [Set("category", "shoes", "נעליים"), Set("color", "white", "לבנות"), Set("size", "38", "מידה 38"), Set("maxPrice", "200", "עד 200")];
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();

        async Task<IReadOnlyList<int>> SearchThenAlternatives(AiChatRequest request, AgentToolService tools)
        {
            var exact = await tools.SearchAsync(request.RunId, changes, 10, default);
            Assert.Empty(exact.Results);
            var alternatives = await tools.FindAlternativesAsync(request.RunId, "price", default);
            Assert.NotEmpty(alternatives.Alternatives);
            return alternatives.Alternatives.Select(item => item.Variant.VariantId).ToArray();
        }

        app.Script = async (request, tools) => Decision(ResponseTypes.Recommendations, recommended: await SearchThenAlternatives(request, tools));
        var (rejectedStatus, _) = await app.ChatAsync(session, message);

        app.Script = async (request, tools) => Decision(ResponseTypes.Alternatives, alternative: await SearchThenAlternatives(request, tools));
        var (status, response) = await app.ChatAsync(session, message);

        Assert.Equal(HttpStatusCode.BadGateway, rejectedStatus);
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(0, response.GetProperty("products").GetArrayLength());
        var alternativesCards = response.GetProperty("alternatives").EnumerateArray().ToArray();
        Assert.NotEmpty(alternativesCards);
        Assert.All(alternativesCards, card =>
        {
            Assert.InRange(card.GetProperty("price").GetDecimal(), 200.01m, 220m);
            Assert.Contains("מהתקציב", card.GetProperty("difference").GetString());
        });
        // The approved budget is not relaxed by showing alternatives.
        Assert.Equal(200m, response.GetProperty("appliedFilters").GetProperty("maxPrice").GetDecimal());
    }

    [Fact]
    public async Task StockAndPriceChangesBeforeTheFinalResponseAreRevalidated()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        var changed = new List<(int Id, int Stock, decimal Price)>();
        app.Script = async (request, tools) =>
        {
            var search = await tools.SearchAsync(request.RunId, InitialChanges, 10, default);
            var ids = search.Results.Select(item => item.Variants[0].VariantId).Take(3).ToArray();
            Assert.True(ids.Length >= 2);
            await using var db = new SmartShopDbContext(fixture.Options);
            var first = await db.ProductVariants.SingleAsync(variant => variant.Id == ids[0]);
            var second = await db.ProductVariants.SingleAsync(variant => variant.Id == ids[1]);
            changed.Add((first.Id, first.StockQuantity, first.Price));
            changed.Add((second.Id, second.StockQuantity, second.Price));
            first.StockQuantity = 0;
            second.Price = 301m;
            await db.SaveChangesAsync();
            return Decision(ResponseTypes.Recommendations, recommended: ids);
        };

        try
        {
            var (status, response) = await app.ChatAsync(session, InitialMessage);

            Assert.Equal(HttpStatusCode.OK, status);
            var shown = response.GetProperty("products").EnumerateArray().Select(card => card.GetProperty("variantId").GetInt32()).ToArray();
            Assert.DoesNotContain(changed[0].Id, shown);
            Assert.DoesNotContain(changed[1].Id, shown);
        }
        finally
        {
            await using var db = new SmartShopDbContext(fixture.Options);
            foreach (var (id, stock, price) in changed)
            {
                await db.ProductVariants.Where(variant => variant.Id == id)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(variant => variant.StockQuantity, stock).SetProperty(variant => variant.Price, price));
            }
        }
    }

    [Fact]
    public async Task SessionsAreIsolatedByOwnerToken()
    {
        using var app = new ChatApp(fixture);
        var owner = await app.CreateSessionAsync();
        var other = await app.CreateSessionAsync();
        app.Script = (_, _) => Task.FromResult(Decision(ResponseTypes.Clarification, message: "מה לחפש?"));

        var foreign = owner with { Token = other.Token };
        var anonymous = owner with { Token = "" };

        Assert.Equal(HttpStatusCode.NotFound, (await app.GetSessionRawAsync(foreign)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.GetSessionRawAsync(anonymous)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await app.ChatAsync(foreign, "נעליים")).Status);
        Assert.Equal(HttpStatusCode.OK, (await app.ChatAsync(owner, "נעליים")).Status);

        await using var db = new SmartShopDbContext(fixture.Options);
        var stored = await db.ChatSessions.AsNoTracking().SingleAsync(item => item.Id == owner.Id);
        Assert.NotEqual(owner.Token, stored.OwnerTokenHash);
        Assert.Equal(SessionTokens.Hash(owner.Token), stored.OwnerTokenHash);
    }

    [Fact]
    public async Task RunsAreBoundToTheirSessionAndExpire()
    {
        await using var db = new SmartShopDbContext(fixture.Options);
        var session = new ChatSession { Id = Guid.NewGuid(), OwnerTokenHash = new string('0', 64), ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) };
        db.ChatSessions.Add(session);
        await db.SaveChangesAsync();
        var store = new AgentRunStore(db, TimeProvider.System);
        var run = await store.CreateAsync(session.Id, 0, "test", new WorkingState(), default);

        await Assert.ThrowsAsync<AgentRunNotAuthorizedException>(() => store.GetActiveAsync(run.RunId, Guid.NewGuid(), default));
        await Assert.ThrowsAsync<AgentRunNotAuthorizedException>(() => store.GetActiveAsync(Guid.NewGuid(), null, default));
        await db.AgentRuns.Where(item => item.RunId == run.RunId)
            .ExecuteUpdateAsync(setters => setters.SetProperty(item => item.ExpiresAt, DateTimeOffset.UtcNow.AddSeconds(-1)));
        db.ChangeTracker.Clear();
        await Assert.ThrowsAsync<AgentRunNotAuthorizedException>(() => store.GetActiveAsync(run.RunId, session.Id, default));
    }

    [Fact]
    public async Task ConcurrentMessagesProduceAVersionConflict()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        var arrived = 0;
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.Script = async (_, _) =>
        {
            if (Interlocked.Increment(ref arrived) == 2)
            {
                bothStarted.SetResult();
            }
            await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            return Decision(ResponseTypes.Clarification, message: "איזה סוג מוצר?");
        };

        var results = await Task.WhenAll(app.ChatAsync(session, "שלום"), app.ChatAsync(session, "היי"));

        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], results.Select(result => result.Status).Order());
        var conflict = results.Single(result => result.Status == HttpStatusCode.Conflict).Body;
        Assert.Equal("session_conflict", conflict.GetProperty("error").GetProperty("code").GetString());
        var state = await app.GetSessionAsync(session);
        Assert.Equal(1, state.GetProperty("version").GetInt32());
        Assert.Equal(2, state.GetProperty("messages").GetArrayLength());
    }

    [Fact]
    public async Task ResetRequiresExplicitIntentOrTrustedAction()
    {
        using var app = new ChatApp(fixture);
        var session = await app.CreateSessionAsync();
        app.Script = async (request, tools) =>
        {
            await tools.SearchAsync(request.RunId, InitialChanges, 10, default);
            return Decision(ResponseTypes.NoMatches);
        };
        await app.ChatAsync(session, InitialMessage);

        // The model tries to reset on an unrelated message: rejected, filters untouched.
        app.Script = async (request, tools) =>
        {
            var attempt = await tools.SearchAsync(request.RunId, [new FilterChange { Field = "all", Op = "reset", Evidence = "תודה" }], 10, default);
            Assert.Equal("rejected", attempt.Status);
            return Decision(ResponseTypes.Clarification, message: "במה עוד אפשר לעזור?");
        };
        var (_, kept) = await app.ChatAsync(session, "תודה");
        Assert.Equal("white", kept.GetProperty("appliedFilters").GetProperty("color").GetString());

        // A trusted "new search" action from the UI authorizes the reset.
        app.Script = async (request, tools) =>
        {
            await tools.SearchAsync(request.RunId, [new FilterChange { Field = "all", Op = "reset", Evidence = "תודה" }], 10, default);
            return Decision(ResponseTypes.Reset);
        };
        var (status, reset) = await app.ChatAsync(session, "תודה", resetSession: true);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("reset", reset.GetProperty("responseType").GetString());
        Assert.Equal(JsonValueKind.Null, reset.GetProperty("appliedFilters").GetProperty("color").ValueKind);
        Assert.Equal(JsonValueKind.Null, reset.GetProperty("appliedFilters").GetProperty("maxPrice").ValueKind);
    }

    private static async Task AssertUncommittedAsync(ChatApp app, SessionHandle session)
    {
        var state = await app.GetSessionAsync(session);
        Assert.Equal(0, state.GetProperty("version").GetInt32());
        Assert.Equal(0, state.GetProperty("messages").GetArrayLength());
        Assert.Equal(JsonValueKind.Null, state.GetProperty("appliedFilters").GetProperty("category").ValueKind);
    }

    private static FilterChange Set(string field, string value, string evidence) =>
        new() { Field = field, Op = FilterOperation.Set, Value = value, Evidence = evidence };

    private static AiChatResponse Decision(string type, IEnumerable<int>? recommended = null, IEnumerable<int>? alternative = null, IEnumerable<int>? referenced = null, string message = "") => new()
    {
        AiMode = "mock",
        ResponseType = type,
        Message = message,
        RecommendedVariantIds = recommended?.ToList() ?? [],
        AlternativeVariantIds = alternative?.ToList() ?? [],
        ReferencedVariantIds = referenced?.ToList() ?? []
    };

    public sealed record SessionHandle(Guid Id, string Token);

    private sealed class ChatApp : IAiClient, IDisposable
    {
        private readonly WebApplicationFactory<Program> _factory;
        private readonly HttpClient _client;

        public ChatApp(CatalogDatabaseFixture fixture)
        {
            _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Development");
                builder.UseSetting("ConnectionStrings:SmartShop", fixture.ConnectionString);
                builder.ConfigureTestServices(services =>
                {
                    services.RemoveAll<IAiClient>();
                    services.AddSingleton<IAiClient>(this);
                });
            });
            _client = _factory.CreateClient();
        }

        public Func<AiChatRequest, AgentToolService, Task<AiChatResponse>> Script
        {
            set => FullScript = async (request, tools) => new AiCallResult(await value(request, tools), null, "mock");
        }

        public Func<AiChatRequest, AgentToolService, Task<AiCallResult>> FullScript { get; set; } =
            (_, _) => Task.FromResult(new AiCallResult(null, "ai_unavailable", null));

        public async Task<AiCallResult> ChatAsync(AiChatRequest request, CancellationToken cancellationToken)
        {
            // Like the MCP endpoint, every tool call runs in its own request scope.
            await using var scope = _factory.Services.CreateAsyncScope();
            return await FullScript(request, scope.ServiceProvider.GetRequiredService<AgentToolService>());
        }

        public async Task<SessionHandle> CreateSessionAsync()
        {
            using var response = await _client.PostAsync("/api/sessions", null);
            Assert.Equal(HttpStatusCode.Created, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>();
            return new SessionHandle(body.GetProperty("sessionId").GetGuid(), body.GetProperty("sessionToken").GetString()!);
        }

        public async Task<(HttpStatusCode Status, JsonElement Body)> ChatAsync(SessionHandle session, string message, bool resetSession = false)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat")
            {
                Content = JsonContent.Create(new { sessionId = session.Id, message, resetSession })
            };
            request.Headers.Add(SessionTokens.HeaderName, session.Token);
            using var response = await _client.SendAsync(request);
            return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
        }

        public async Task<HttpResponseMessage> GetSessionRawAsync(SessionHandle session)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/sessions/{session.Id}");
            request.Headers.Add(SessionTokens.HeaderName, session.Token);
            return await _client.SendAsync(request);
        }

        public async Task<JsonElement> GetSessionAsync(SessionHandle session)
        {
            using var response = await GetSessionRawAsync(session);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        public void Dispose()
        {
            _client.Dispose();
            _factory.Dispose();
        }
    }
}
