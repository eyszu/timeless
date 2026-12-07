using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace BlogApp;

/// <summary>PBKDF2-SHA256 password hashing. Stored as pbkdf2-sha256$iterations$salt$hash.</summary>
public sealed class PasswordHasher(int iterations)
{
    private readonly string _dummy = HashCore("not-a-real-password", iterations);

    private static string HashCore(string password, int iterations)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256${iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    private static bool VerifyCore(string password, string stored)
    {
        string[] p = stored.Split('$');
        if (p.Length != 4 || p[0] != "pbkdf2-sha256")
        {
            return false;
        }

        byte[] expected = Convert.FromBase64String(p[3]);
        byte[] actual = Rfc2898DeriveBytes.Pbkdf2(password, Convert.FromBase64String(p[2]), int.Parse(p[1]), HashAlgorithmName.SHA256, expected.Length);
        return CryptographicOperations.FixedTimeEquals(expected, actual);
    }

    // PBKDF2 is deliberately slow, so it runs on the thread pool and never blocks an Enigma reactor.
    public Task<string> HashAsync(string password) => Task.Run(() => HashCore(password, iterations));

    public Task<bool> VerifyAsync(string password, string? stored) => Task.Run(() => VerifyCore(password, stored ?? _dummy) && stored != null);
}

public static class Tokens
{
    /// <summary>A random URL-safe token to give to the user. Only its hash is stored.</summary>
    public static string New() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token))).ToLowerInvariant();
}

public static partial class Slugs
{
    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NonAlnum();

    public static string From(string title)
    {
        string s = NonAlnum().Replace(title.Normalize(System.Text.NormalizationForm.FormD).ToLowerInvariant(), "-").Trim('-');
        if (s.Length > 60)
        {
            s = s[..60].TrimEnd('-');
        }

        return s.Length == 0 ? "post" : s;
    }

    public static string WithSuffix(string slug) => $"{slug}-{Convert.ToHexString(RandomNumberGenerator.GetBytes(3)).ToLowerInvariant()}";
}
