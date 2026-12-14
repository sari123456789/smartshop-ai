using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SmartShop.Api.Agent;
using SmartShop.Api.Chat;
using SmartShop.Api.Data;
using SmartShop.Api.Hosting;
using SmartShop.Api.Mcp;
using SmartShop.Api.Security;
using SmartShop.Api.Semantic;
using SmartShop.Api.Services;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Server;

var builder = WebApplication.CreateBuilder(args);
var isDevelopment = builder.Environment.IsDevelopment();
var isAdminCommand = AdminCommands.IsAdminCommand(args);

var connectionString = builder.Configuration.GetConnectionString("SmartShop")
    ?? Environment.GetEnvironmentVariable("SMARTSHOP_CONNECTION_STRING")
    ?? throw new InvalidOperationException("Configure ConnectionStrings:SmartShop or SMARTSHOP_CONNECTION_STRING.");

// Admin commands (migrate/seed/index) run as one-off jobs and do not need the serving configuration.
if (!isAdminCommand)
{
    var configurationErrors = ProductionConfiguration.Validate(builder.Configuration, isDevelopment);
    if (configurationErrors.Count > 0)
    {
        throw new InvalidOperationException("Invalid production configuration: " + string.Join(" ", configurationErrors));
    }
}

builder.WebHost.UseUrls(ProductionConfiguration.ResolveListenUrl(isDevelopment, Environment.GetEnvironmentVariable("PORT")));
if (!isDevelopment)
{
    builder.Logging.ClearProviders();
    builder.Logging.AddConsole(options => options.FormatterName = CloudLoggingFormatter.FormatterName)
        .AddConsoleFormatter<CloudLoggingFormatter, Microsoft.Extensions.Logging.Console.ConsoleFormatterOptions>();
}

builder.Services.AddDbContext<SmartShopDbContext>(options => options.UseNpgsql(connectionString));
builder.Services.AddScoped<ICatalogService, CatalogService>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<AgentRunStore>();
builder.Services.AddScoped<AgentToolService>();
builder.Services.AddScoped<FinalResponseValidator>();
builder.Services.AddScoped<ChatService>();
builder.Services.AddScoped<SemanticRanker>();
builder.Services.AddScoped<ProductEmbeddingIndexer>();
builder.Services.Configure<EmbeddingOptions>(builder.Configuration.GetSection("Embeddings"));
builder.Services.AddSingleton<IAccessTokenSource, AdcAccessTokenSource>();
var embeddingOptions = builder.Configuration.GetSection("Embeddings").Get<EmbeddingOptions>() ?? new EmbeddingOptions();
switch (embeddingOptions.Mode?.Trim().ToLowerInvariant())
{
    case "mock":
        builder.Services.AddSingleton<IEmbeddingProvider, MockEmbeddingProvider>();
        break;
    case "vertex":
        builder.Services.AddHttpClient<IEmbeddingProvider, VertexEmbeddingProvider>(client =>
            client.Timeout = TimeSpan.FromSeconds(embeddingOptions.TimeoutSeconds));
        break;
    default:
        // No silent default: semantic ranking reports embedding_unavailable until a mode is chosen.
        builder.Services.AddSingleton<IEmbeddingProvider, DisabledEmbeddingProvider>();
        break;
}

// Service-to-service authentication with Google-issued ID tokens.
builder.Services.Configure<ServiceAuthOptions>(builder.Configuration.GetSection("ServiceAuth"));
builder.Services.AddSingleton<IServiceTokenValidator, GoogleServiceTokenValidator>();
builder.Services.AddSingleton<IIdentityTokenProvider, GoogleIdentityTokenProvider>();

var aiOptions = builder.Configuration.GetSection("Ai").Get<AiOptions>() ?? new AiOptions();
var aiAudience = builder.Configuration["Ai:Audience"];
var aiClient = builder.Services.AddHttpClient<IAiClient, HttpAiClient>(client =>
{
    client.BaseAddress = new Uri(aiOptions.BaseUrl);
    client.Timeout = TimeSpan.FromSeconds(aiOptions.TimeoutSeconds);
});
if (!string.IsNullOrWhiteSpace(aiAudience))
{
    // Every call to the private AI service carries an ID token minted for that service's URL.
    aiClient.AddHttpMessageHandler(services => new ServiceIdentityHandler(services.GetRequiredService<IIdentityTokenProvider>(), aiAudience));
}

var mcpEnabled = ProductionConfiguration.IsMcpEnabled(builder.Configuration, isDevelopment);
if (mcpEnabled)
{
    builder.Services.AddMcpServer()
        .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
        .WithTools<SmartShopMcpTools>();
}
builder.Services.AddPublicRateLimiting(builder.Configuration);
builder.Services.AddControllers();
builder.Services.AddOpenApi();

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

// Serves the built Angular app (index.html + hashed assets) from the web root, same origin as /api.
// The only client-side route is /catalog (mapped explicitly below); there is no catch-all fallback,
// so unknown /api and /mcp paths still return 404.
app.UseForwardedHeaders();
app.UseDefaultFiles();
app.UseStaticFiles();
// Opt-in per endpoint ([EnableRateLimiting]); /mcp, health and static files carry no policy.
app.UseRateLimiter();

var serviceAuth = app.Services.GetRequiredService<IOptions<ServiceAuthOptions>>().Value;
if (mcpEnabled && ProductionConfiguration.IsServiceAuthEnabled(serviceAuth, isDevelopment))
{
    app.UseWhen(context => context.Request.Path.StartsWithSegments("/mcp"),
        branch => branch.UseMiddleware<McpServiceAuthMiddleware>());
}

// Liveness: the process answers. Readiness: dependencies (PostgreSQL) are reachable.
app.MapGet("/health/live", () => Results.Ok(new { status = "alive" }));
app.MapGet("/health/ready", CheckDatabaseAsync);
app.MapGet("/health", CheckDatabaseAsync);

app.MapControllers();

if (mcpEnabled)
{
    app.MapMcp("/mcp");
}
if (app.Environment.IsDevelopment())
{
    // Development-only helper so smoke tests can obtain an authorized AgentRun without a chat turn.
    app.MapPost("/internal/dev/agent-runs", DevAgentRuns.CreateAsync);
}

if (args.Contains(AdminCommands.IndexEmbeddings, StringComparer.OrdinalIgnoreCase))
{
    await using var scope = app.Services.CreateAsyncScope();
    var report = await scope.ServiceProvider.GetRequiredService<ProductEmbeddingIndexer>().IndexAsync(CancellationToken.None);
    app.Logger.LogInformation("Embedding index {ModelId}: {Total} products, {Embedded} embedded, {Unchanged} unchanged",
        report.ModelId, report.Total, report.Embedded, report.Unchanged);
    return;
}

if (args.Contains(AdminCommands.Migrate, StringComparer.OrdinalIgnoreCase))
{
    // Schema only; safe for production jobs. Demo data is a separate, explicit --seed.
    await using var scope = app.Services.CreateAsyncScope();
    await scope.ServiceProvider.GetRequiredService<SmartShopDbContext>().Database.MigrateAsync();
    app.Logger.LogInformation("Database migrations applied");
    return;
}

if (args.Contains(AdminCommands.Seed, StringComparer.OrdinalIgnoreCase))
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<SmartShopDbContext>();
    await db.Database.MigrateAsync();
    await DbSeeder.SeedAsync(db);
    return;
}

// עמוד הקטלוג של Angular (ניתוב בצד הלקוח): רענון או קישור ישיר ל-/catalog מגיש את index.html. נתיב מפורש בלבד.
app.MapFallbackToFile("/catalog", "index.html");

app.Run();

static async Task<IResult> CheckDatabaseAsync(SmartShopDbContext db, CancellationToken cancellationToken)
{
    try
    {
        return await db.Database.CanConnectAsync(cancellationToken)
            ? Results.Ok(new { status = "healthy" })
            : Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Database unavailable");
    }
    catch (Exception)
    {
        return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Database unavailable");
    }
}

public partial class Program;
