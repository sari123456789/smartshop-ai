using System.Security.Cryptography;
using System.Text;

namespace SmartShop.Api.Chat;

/// <summary>Anonymous session owner tokens: 256 random bits, stored only as a SHA-256 hash.</summary>
public static class SessionTokens
{
    public const string HeaderName = "X-Session-Token";

    public static (string Token, string Hash) Create()
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return (token, Hash(token));
    }

    public static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    public static bool Verify(string? token, string storedHash)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 100)
        {
            return false;
        }
        return CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(Hash(token)),
            Encoding.ASCII.GetBytes(storedHash));
    }
}
