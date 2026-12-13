using SmartShop.Api.Chat;
using SmartShop.Api.Security;
using SmartShop.Api.Semantic;

namespace SmartShop.Api.Hosting;

public static class AdminCommands
{
    public const string Migrate = "--migrate";
    public const string Seed = "--seed";
    public const string IndexEmbeddings = "--index-embeddings";

    public static bool IsAdminCommand(string[] args) =>
        args.Any(arg => arg.Equals(Migrate, StringComparison.OrdinalIgnoreCase)
            || arg.Equals(Seed, StringComparison.OrdinalIgnoreCase)
            || arg.Equals(IndexEmbeddings, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Startup checks so a misconfigured production instance fails fast instead of serving insecurely.</summary>
public static class ProductionConfiguration
{
    public const int DevelopmentPort = 5187;
    public const int DefaultContainerPort = 8080;

    /// <summary>Cloud Run injects PORT; Development keeps the loopback-only address used by local tools.</summary>
    public static string ResolveListenUrl(bool isDevelopment, string? port)
    {
        if (!string.IsNullOrWhiteSpace(port))
        {
            if (!int.TryParse(port, out var value) || value is < 1 or > 65535)
            {
                throw new InvalidOperationException("PORT must be a number between 1 and 65535.");
            }
            return $"http://0.0.0.0:{value}";
        }
        return isDevelopment ? $"http://127.0.0.1:{DevelopmentPort}" : $"http://0.0.0.0:{DefaultContainerPort}";
    }

    public static bool IsServiceAuthEnabled(ServiceAuthOptions options, bool isDevelopment) => options.Enabled ?? !isDevelopment;

    public static bool IsMcpEnabled(IConfiguration configuration, bool isDevelopment) =>
        configuration.GetValue<bool?>("Mcp:Enabled") ?? isDevelopment;

    /// <summary>Returns problems with the serving configuration; empty when valid. Values are never included.</summary>
    public static IReadOnlyList<string> Validate(IConfiguration configuration, bool isDevelopment)
    {
        if (isDevelopment)
        {
            return [];
        }

        var errors = new List<string>();
        var serviceAuth = configuration.GetSection("ServiceAuth").Get<ServiceAuthOptions>() ?? new ServiceAuthOptions();
        if (serviceAuth.Enabled == false)
        {
            errors.Add("ServiceAuth:Enabled cannot be false outside Development.");
        }
        if (IsMcpEnabled(configuration, isDevelopment))
        {
            if (!IsAbsoluteUrl(serviceAuth.Audience))
            {
                errors.Add("ServiceAuth:Audience must be this service's absolute URL when MCP is enabled.");
            }
            if (serviceAuth.AllowedCallers.Length == 0 || serviceAuth.AllowedCallers.Any(string.IsNullOrWhiteSpace))
            {
                errors.Add("ServiceAuth:AllowedCallers must list the AI service account email(s).");
            }
        }

        var ai = configuration.GetSection("Ai").Get<AiOptions>();
        if (ai is null || !IsAbsoluteUrl(ai.BaseUrl))
        {
            errors.Add("Ai:BaseUrl must be an absolute URL.");
        }
        if (!IsAbsoluteUrl(configuration["Ai:Audience"]))
        {
            errors.Add("Ai:Audience must be the AI service URL so outgoing calls carry an ID token.");
        }

        var embeddings = configuration.GetSection("Embeddings").Get<EmbeddingOptions>() ?? new EmbeddingOptions();
        switch (embeddings.Mode?.Trim().ToLowerInvariant())
        {
            case "vertex" when string.IsNullOrWhiteSpace(embeddings.Project):
                errors.Add("Embeddings:Project is required when Embeddings:Mode is vertex.");
                break;
            case "vertex" or "mock" or "disabled":
                break;
            default:
                errors.Add("Embeddings:Mode must be set explicitly to vertex, mock or disabled.");
                break;
        }
        return errors;
    }

    private static bool IsAbsoluteUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
}
