using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;

namespace CoSync.Server;

/// <summary>
/// Milestone 1 auth: per-user random access tokens, stored server-side only as SHA-256 hashes.
/// Replaced by GitHub/Google sign-in in milestone 5.
/// </summary>
public sealed class TokenAuthenticator(IOptionsMonitor<CoSyncOptions> options)
{
    /// <returns>The user's name, or null if the token is not valid.</returns>
    public string? Authenticate(string token)
    {
        if (string.IsNullOrEmpty(token) || token.Length > 256) return null;

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        string? match = null;
        // Check every entry so timing doesn't reveal which one matched.
        foreach (var user in options.CurrentValue.Users)
        {
            if (user.TokenSha256.Length != 64 || string.IsNullOrWhiteSpace(user.Name)) continue;
            byte[] expected;
            try { expected = Convert.FromHexString(user.TokenSha256); }
            catch (FormatException) { continue; }
            if (CryptographicOperations.FixedTimeEquals(hash, expected)) match = user.Name.Trim();
        }
        return match;
    }

    public static string NewToken() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
}
