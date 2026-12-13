using System.Collections.Concurrent;
using Google.Apis.Auth;
using Google.Apis.Auth.OAuth2;
using Microsoft.Extensions.Options;

namespace SmartShop.Api.Security;

public sealed class ServiceAuthOptions
{
    // null = environment default: off in Development (loopback-only), always on elsewhere.
    public bool? Enabled { get; set; }
    // Expected "aud" of incoming Google ID tokens: this service's own public URL.
    public string? Audience { get; set; }
    // Service account emails allowed to call protected routes (the AI service identity).
    public string[] AllowedCallers { get; set; } = [];
}

public sealed record ServiceIdentity(string Email, bool EmailVerified, string Issuer);

/// <summary>Verifies a Google-issued OIDC ID token. Returns null for any invalid token.</summary>
public interface IServiceTokenValidator
{
    Task<ServiceIdentity?> ValidateAsync(string token, string audience, CancellationToken cancellationToken);
}

/// <summary>
/// Uses Google's official library: verifies the RS256 signature against Google's published keys,
/// the issuer (accounts.google.com), the audience and the expiry.
/// </summary>
public sealed class GoogleServiceTokenValidator(ILogger<GoogleServiceTokenValidator> logger) : IServiceTokenValidator
{
    public async Task<ServiceIdentity?> ValidateAsync(string token, string audience, CancellationToken cancellationToken)
    {
        try
        {
            var payload = await GoogleJsonWebSignature.ValidateAsync(token, new GoogleJsonWebSignature.ValidationSettings
            {
                Audience = [audience],
                IssuedAtClockTolerance = TimeSpan.FromSeconds(30),
                ExpirationTimeClockTolerance = TimeSpan.FromSeconds(30)
            });
            return string.IsNullOrEmpty(payload.Email) ? null : new ServiceIdentity(payload.Email, payload.EmailVerified, payload.Issuer);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Fail closed: malformed JWTs surface as JSON/format exceptions, not only InvalidJwtException,
            // and an unreachable key endpoint must not let a request through either.
            // The reason type is logged; the token itself never is.
            logger.LogWarning("Rejected service token: {Reason}", exception.GetType().Name);
            return null;
        }
    }
}

/// <summary>Obtains Google ID tokens for outgoing service-to-service calls.</summary>
public interface IIdentityTokenProvider
{
    Task<string> GetTokenAsync(string audience, CancellationToken cancellationToken);
}

/// <summary>
/// ADC-based: on Cloud Run the attached service account mints tokens through the metadata server.
/// Local user credentials (gcloud auth application-default login) cannot mint ID tokens for an audience,
/// which is why outgoing authentication is only configured outside Development.
/// </summary>
public sealed class GoogleIdentityTokenProvider : IIdentityTokenProvider
{
    private readonly ConcurrentDictionary<string, Lazy<Task<OidcToken>>> _tokens = new();

    public async Task<string> GetTokenAsync(string audience, CancellationToken cancellationToken)
    {
        var token = await _tokens.GetOrAdd(audience, key => new Lazy<Task<OidcToken>>(async () =>
        {
            var credential = await GoogleCredential.GetApplicationDefaultAsync();
            return await credential.GetOidcTokenAsync(OidcTokenOptions.FromTargetAudience(key));
        })).Value;
        // OidcToken caches the JWT and refreshes it before expiry.
        return await token.GetAccessTokenAsync(cancellationToken);
    }
}

/// <summary>Adds a Google ID token for the downstream service to every outgoing request.</summary>
public sealed class ServiceIdentityHandler(IIdentityTokenProvider tokens, string audience) : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string token;
        try
        {
            token = await tokens.GetTokenAsync(audience, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Surfaces as "AI service unavailable"; the request is never sent without credentials.
            throw new HttpRequestException("Could not obtain a service identity token.", exception);
        }
        // Cloud Run IAM reads X-Serverless-Authorization when present; the app verifies Authorization itself.
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        request.Headers.TryAddWithoutValidation("X-Serverless-Authorization", $"Bearer {token}");
        return await base.SendAsync(request, cancellationToken);
    }
}

/// <summary>
/// Protects /mcp at the application level. The public service must allow unauthenticated browser
/// traffic, so Cloud Run IAM cannot protect this route. Only the standard Authorization header is
/// read; any identity header a client could set is ignored.
/// </summary>
public sealed class McpServiceAuthMiddleware(RequestDelegate next, IServiceTokenValidator validator, IOptions<ServiceAuthOptions> options, ILogger<McpServiceAuthMiddleware> logger)
{
    private readonly ServiceAuthOptions _options = options.Value;

    public async Task InvokeAsync(HttpContext context)
    {
        var header = context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal) || header.Length <= "Bearer ".Length)
        {
            await RejectAsync(context, StatusCodes.Status401Unauthorized, "missing_token");
            return;
        }

        var identity = await validator.ValidateAsync(header["Bearer ".Length..].Trim(), _options.Audience!, context.RequestAborted);
        if (identity is null)
        {
            await RejectAsync(context, StatusCodes.Status401Unauthorized, "invalid_token");
            return;
        }
        if (!identity.EmailVerified || !_options.AllowedCallers.Contains(identity.Email, StringComparer.OrdinalIgnoreCase))
        {
            logger.LogWarning("MCP caller not allowed: {Caller}", identity.Email);
            await RejectAsync(context, StatusCodes.Status403Forbidden, "caller_not_allowed");
            return;
        }

        await next(context);
    }

    private Task RejectAsync(HttpContext context, int status, string reason)
    {
        logger.LogWarning("MCP request rejected: {Reason}", reason);
        context.Response.StatusCode = status;
        if (status == StatusCodes.Status401Unauthorized)
        {
            context.Response.Headers.WWWAuthenticate = "Bearer";
        }
        return context.Response.WriteAsJsonAsync(new { error = reason });
    }
}
