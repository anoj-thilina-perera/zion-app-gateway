using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace Zion.AppGateway;

/// <summary>
/// Creates API keys and their hashes. Only the hash is stored, so nobody can read a key from the
/// route files, a backup or the log. A plain SHA-256 is enough, because the keys are random.
/// </summary>
public static class ApiKey
{
    // A fixed start makes a key that was published by accident easy to find.
    private const string Start = "zgw_";

    public static string Create() => Start + WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string key) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}
