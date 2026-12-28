using System.Security.Cryptography;
using System.Text;

namespace IdemPipeline.Api.Security;

public static class ApiKeyHasher
{
    /// <summary>SHA-256 of the UTF-8 bytes of <paramref name="rawKey"/>, lowercase hex.</summary>
    public static string Hash(string rawKey) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawKey)));

    /// <summary>Constant-time comparison of the hash of <paramref name="rawKey"/> with <paramref name="expectedHash"/>.</summary>
    public static bool Verify(string rawKey, string expectedHash)
    {
        var actual = Encoding.ASCII.GetBytes(Hash(rawKey));
        var expected = Encoding.ASCII.GetBytes(expectedHash.Trim().ToLowerInvariant());
        return CryptographicOperations.FixedTimeEquals(actual, expected);
    }
}
