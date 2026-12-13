using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Configuration;
using ModelContextProtocol.Client;
using SmartShop.Api.Hosting;
using SmartShop.Api.Security;
using Xunit;

namespace SmartShop.Api.IntegrationTests;

/// <summary>
/// Production-mode behaviour. Google token verification is replaced by a test double that emulates the
/// audience check; these tests do NOT verify real Google-issued tokens (that happens in Phase 7B on Cloud Run).
/// </summary>
public sealed class ProductionReadinessTests(CatalogDatabaseFixture fixture) : IClassFixture<CatalogDatabaseFixture>
{
    public const string ApiAudience = "https://smartshop-api.example.test";
    public const string AiServiceAccount = "smartshop-ai@test-project.iam.gserviceaccount.com";

    public static readonly (string Key, string Value)[] ValidProductionSettings =
    [
        ("ServiceAuth:Audience", ApiAudience),
        ("ServiceAuth:AllowedCallers:0", AiServiceAccount),
        ("Ai:BaseUrl", "https://smartshop-ai.example.test"),
        ("Ai:Audience", "https://smartshop-ai.example.test"),
        ("Embeddings:Mode", "mock")
    ];

    [Theory]
    [InlineData("ServiceAuth:Audience", "", "ServiceAuth:Audience")]
    [InlineData("ServiceAuth:AllowedCallers:0", "", "ServiceAuth:AllowedCallers")]
    [InlineData("ServiceAuth:Enabled", "false", "ServiceAuth:Enabled")]
    [InlineData("Ai:Audience", "", "Ai:Audience")]
    [InlineData("Embeddings:Mode", "", "Embeddings:Mode")]
    [InlineData("Embeddings:Mode", "vertex", "Embeddings:Project")]
    public void ProductionConfigurationIsValidated(string key, string value, string expectedError)
    {
        var settings = ValidProductionSettings.Append(("Mcp:Enabled", "true")).ToDictionary(item => item.Item1, item => (string?)item.Item2);
        settings[key] = value;
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();

        Assert.Empty(ProductionConfiguration.Validate(new ConfigurationBuilder().AddInMemoryCollection(
            ValidProductionSettings.Append(("Mcp:Enabled", "true")).ToDictionary(item => item.Item1, item => (string?)item.Item2)).Build(), isDevelopment: false));
        Assert.Contains(ProductionConfiguration.Validate(configuration, isDevelopment: false), error => error.Contains(expectedError));
        Assert.Empty(ProductionConfiguration.Validate(configuration, isDevelopment: true));
    }

    [Fact]
    public void ProductionStartupFailsFastWithoutServiceAuthentication()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:SmartShop", fixture.ConnectionString);
            builder.UseSetting("Mcp:Enabled", "true");
        });

        var exception = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("ServiceAuth:Audience", exception.ToString());
    }

    [Theory]
    [InlineData(true, null, "http://127.0.0.1:5187")]
    [InlineData(false, null, "http://0.0.0.0:8080")]
    [InlineData(false, "9000", "http://0.0.0.0:9000")]
    [InlineData(true, "8080", "http://0.0.0.0:8080")]
    public void ListenAddressFollowsCloudRunPort(bool isDevelopment, string? port, string expected) =>
        Assert.Equal(expected, ProductionConfiguration.ResolveListenUrl(isDevelopment, port));

    [Fact]
    public async Task PublicApiIsAccessibleWithoutServiceCredentials()
    {
        using var factory = Production();
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/ready")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/catalog/colors")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await client.PostAsync("/api/sessions", null)).StatusCode);
    }

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData("Basic abc", HttpStatusCode.Unauthorized)]
    [InlineData("Bearer not-a-google-token", HttpStatusCode.Unauthorized)]
    [InlineData("Bearer google|" + AiServiceAccount + "|https://some-other-service.example.test", HttpStatusCode.Unauthorized)]
    [InlineData("Bearer google|attacker@evil.iam.gserviceaccount.com|" + ApiAudience, HttpStatusCode.Forbidden)]
    [InlineData("Bearer google|" + AiServiceAccount + "|" + ApiAudience + "|unverified", HttpStatusCode.Forbidden)]
    public async Task ProductionMcpRejectsMissingInvalidAndUnauthorizedTokens(string? authorization, HttpStatusCode expected)
    {
        using var factory = Production();
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent("{}") };
        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        using var response = await client.SendAsync(request);

        Assert.Equal(expected, response.StatusCode);
        if (expected == HttpStatusCode.Unauthorized)
        {
            Assert.Equal("Bearer", response.Headers.WwwAuthenticate.Single().Scheme);
        }
    }

    [Fact]
    public async Task ClientSuppliedIdentityHeadersAreIgnored()
    {
        using var factory = Production();
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = new StringContent("{}") };
        request.Headers.TryAddWithoutValidation("X-Serverless-Authorization", $"Bearer google|{AiServiceAccount}|{ApiAudience}");
        request.Headers.TryAddWithoutValidation("X-Goog-Authenticated-User-Email", $"accounts.google.com:{AiServiceAccount}");
        request.Headers.TryAddWithoutValidation("X-Forwarded-User", AiServiceAccount);

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task AuthorizedServiceIdentityCanUseProductionMcp()
    {
        using var factory = Production();
        var httpClient = factory.CreateClient();
        httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", $"google|{AiServiceAccount}|{ApiAudience}");
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri("http://localhost/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp
        }, httpClient);
        await using var mcp = await McpClient.CreateAsync(transport, loggerFactory: NullLoggerFactory.Instance);

        var tools = await mcp.ListToolsAsync();

        Assert.Equal(4, tools.Count);
    }

    [Fact]
    public async Task DevelopmentOnlyEndpointsAreNotMappedInProduction()
    {
        using var factory = Production();
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/internal/dev/agent-runs", new StringContent("{}"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/openapi/v1.json")).StatusCode);
    }

    [Fact]
    public async Task AngularAndApiAreServedFromTheSameOrigin()
    {
        var webRoot = Directory.CreateTempSubdirectory("smartshop-webroot").FullName;
        await File.WriteAllTextAsync(Path.Combine(webRoot, "index.html"), "<!doctype html><html lang=\"he\" dir=\"rtl\"><body><app-root></app-root></body></html>");
        await File.WriteAllTextAsync(Path.Combine(webRoot, "main-TEST.js"), "console.log('app');");
        try
        {
            using var factory = Production(builder => builder.UseSetting(WebHostDefaults.WebRootKey, webRoot));
            using var client = factory.CreateClient();

            var index = await client.GetAsync("/");
            Assert.Equal(HttpStatusCode.OK, index.StatusCode);
            Assert.Contains("dir=\"rtl\"", await index.Content.ReadAsStringAsync());
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/main-TEST.js")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/catalog/categories")).StatusCode);
            // No SPA fallback: unknown API routes are real 404s, not index.html.
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/does-not-exist")).StatusCode);
        }
        finally
        {
            Directory.Delete(webRoot, recursive: true);
        }
    }

    [Fact]
    public async Task LivenessDoesNotDependOnTheDatabaseButReadinessDoes()
    {
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:SmartShop", "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=2");
        });
        using var client = factory.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/health/ready")).StatusCode);
    }

    [Fact]
    public async Task OutgoingCallsCarryAnIdTokenForTheTargetAudience()
    {
        var provider = new FakeTokenProvider();
        var inner = new CapturingHandler();
        using var client = new HttpClient(new ServiceIdentityHandler(provider, "https://smartshop-ai.example.test") { InnerHandler = inner });

        await client.PostAsync("https://smartshop-ai.example.test/agent/chat", new StringContent("{}"));

        Assert.Equal("https://smartshop-ai.example.test", provider.RequestedAudience);
        Assert.Equal("Bearer id-token-for-https://smartshop-ai.example.test", inner.Authorization);
        Assert.Equal("Bearer id-token-for-https://smartshop-ai.example.test", inner.ServerlessAuthorization);
    }

    [Fact]
    public async Task OutgoingCallsAreNotSentWithoutAToken()
    {
        var inner = new CapturingHandler();
        using var client = new HttpClient(new ServiceIdentityHandler(new FakeTokenProvider { Fail = true }, "https://ai") { InnerHandler = inner });

        await Assert.ThrowsAsync<HttpRequestException>(() => client.PostAsync("https://ai/agent/chat", new StringContent("{}")));
        Assert.Null(inner.Authorization);
    }

    [Theory]
    [InlineData("abc.def.ghi")]
    [InlineData("not-a-jwt")]
    [InlineData("eyJhbGciOiJub25lIn0.eyJlbWFpbCI6ImFAYi5jIn0.")]
    public async Task RealGoogleValidatorFailsClosedOnMalformedTokens(string token)
    {
        // Uses the production validator (no test double): malformed or unsigned tokens are rejected
        // before any key lookup. Acceptance of genuine Google tokens is only verifiable on Cloud Run.
        var validator = new GoogleServiceTokenValidator(NullLogger<GoogleServiceTokenValidator>.Instance);

        Assert.Null(await validator.ValidateAsync(token, ApiAudience, default));
    }

    [Fact]
    public void CloudLogsAreSingleLineJsonWithSeverity()
    {
        var formatter = new CloudLoggingFormatter();
        using var writer = new StringWriter();
        var entry = new Microsoft.Extensions.Logging.Abstractions.LogEntry<string>(
            LogLevel.Warning, "SmartShop.Test", new EventId(7), "MCP request rejected: missing_token", null, (state, _) => state);

        formatter.Write(entry, null, writer);

        var json = JsonDocument.Parse(writer.ToString()).RootElement;
        Assert.Equal("WARNING", json.GetProperty("severity").GetString());
        Assert.Equal("MCP request rejected: missing_token", json.GetProperty("message").GetString());
        Assert.Single(writer.ToString().Trim().Split('\n'));
    }

    private WebApplicationFactory<Program> Production(Action<IWebHostBuilder>? configure = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("ConnectionStrings:SmartShop", fixture.ConnectionString);
            builder.UseSetting("Mcp:Enabled", "true");
            foreach (var (key, value) in ValidProductionSettings)
            {
                builder.UseSetting(key, value);
            }
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IServiceTokenValidator>();
                services.AddSingleton<IServiceTokenValidator, FakeGoogleTokenValidator>();
            });
            configure?.Invoke(builder);
        });

    /// <summary>
    /// Test double. Accepts "google|{email}|{audience}[|unverified]" and, like the real validator,
    /// rejects tokens minted for a different audience.
    /// </summary>
    private sealed class FakeGoogleTokenValidator : IServiceTokenValidator
    {
        public Task<ServiceIdentity?> ValidateAsync(string token, string audience, CancellationToken cancellationToken)
        {
            var parts = token.Split('|');
            var valid = parts.Length is 3 or 4 && parts[0] == "google" && parts[2] == audience;
            return Task.FromResult(valid
                ? new ServiceIdentity(parts[1], EmailVerified: parts.Length == 3, "https://accounts.google.com")
                : null);
        }
    }

    private sealed class FakeTokenProvider : IIdentityTokenProvider
    {
        public string? RequestedAudience { get; private set; }
        public bool Fail { get; init; }

        public Task<string> GetTokenAsync(string audience, CancellationToken cancellationToken)
        {
            RequestedAudience = audience;
            return Fail ? throw new InvalidOperationException("metadata server unavailable") : Task.FromResult($"id-token-for-{audience}");
        }
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string? Authorization { get; private set; }
        public string? ServerlessAuthorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Authorization = request.Headers.Authorization?.ToString();
            ServerlessAuthorization = request.Headers.TryGetValues("X-Serverless-Authorization", out var values) ? values.Single() : null;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
