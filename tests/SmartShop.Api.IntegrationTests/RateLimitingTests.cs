using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace SmartShop.Api.IntegrationTests;

/// <summary>Public endpoints are limited per client address; internal and infrastructure routes are not.</summary>
public sealed class RateLimitingTests(CatalogDatabaseFixture fixture) : IClassFixture<CatalogDatabaseFixture>
{
    private const int ChatLimit = 2;
    private const int SessionLimit = 3;

    [Fact]
    public async Task ChatReturns429WithRetryAfterOnceTheClientLimitIsUsed()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        for (var i = 0; i < ChatLimit; i++)
        {
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await PostChat(client, "203.0.113.10")).StatusCode);
        }
        using var rejected = await PostChat(client, "203.0.113.10");

        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        Assert.True(rejected.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        using var body = JsonDocument.Parse(await rejected.Content.ReadAsStringAsync());
        Assert.Equal("rate_limited", body.RootElement.GetProperty("error").GetProperty("code").GetString());
    }

    [Fact]
    public async Task ClientsArePartitionedByTheLastForwardedAddress()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        for (var i = 0; i < ChatLimit; i++)
        {
            await PostChat(client, $"198.51.100.{i}, 203.0.113.20");
        }

        // Values a client prepends itself do not create a new partition...
        Assert.Equal(HttpStatusCode.TooManyRequests, (await PostChat(client, "192.0.2.99, 203.0.113.20")).StatusCode);
        // ...while a different real client is unaffected.
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await PostChat(client, "203.0.113.21")).StatusCode);
    }

    [Fact]
    public async Task SessionEndpointsHaveTheirOwnLimit()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        for (var i = 0; i < SessionLimit; i++)
        {
            Assert.Equal(HttpStatusCode.Created, (await PostSession(client, "203.0.113.30")).StatusCode);
        }
        Assert.Equal(HttpStatusCode.TooManyRequests, (await PostSession(client, "203.0.113.30")).StatusCode);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await PostChat(client, "203.0.113.30")).StatusCode);
    }

    [Fact]
    public async Task McpHealthAndCatalogAreNotLimited()
    {
        using var factory = CreateFactory();
        using var client = factory.CreateClient();

        for (var i = 0; i < ChatLimit + SessionLimit + 3; i++)
        {
            using var mcp = new HttpRequestMessage(HttpMethod.Post, "/mcp")
            {
                Content = JsonContent.Create(new { jsonrpc = "2.0", id = i, method = "ping" })
            };
            mcp.Headers.Accept.ParseAdd("application/json");
            mcp.Headers.Accept.ParseAdd("text/event-stream");
            mcp.Headers.Add("X-Forwarded-For", "203.0.113.40");

            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await client.SendAsync(mcp)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/catalog/colors")).StatusCode);
        }
    }

    private WebApplicationFactory<Program> CreateFactory() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:SmartShop", fixture.ConnectionString);
            builder.UseSetting("RateLimiting:ChatPermitsPerMinute", ChatLimit.ToString());
            builder.UseSetting("RateLimiting:SessionPermitsPerMinute", SessionLimit.ToString());
        });

    // An empty body fails validation (400) but still consumes a permit: the limiter runs before the endpoint.
    private static Task<HttpResponseMessage> PostChat(HttpClient client, string forwardedFor)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/chat") { Content = JsonContent.Create(new { }) };
        request.Headers.Add("X-Forwarded-For", forwardedFor);
        return client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> PostSession(HttpClient client, string forwardedFor)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/sessions");
        request.Headers.Add("X-Forwarded-For", forwardedFor);
        return client.SendAsync(request);
    }
}
