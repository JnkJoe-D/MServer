using System.Security.Cryptography;
using System.Text;
using Game.Online.Protocol;

namespace MServer.Online;

internal static class AccountCredentials
{
    private const int Iterations = 600_000;

    public static bool TryNormalize(Credentials request, out string username)
    {
        username = request.Username.Trim().ToLowerInvariant();
        return username.Length is >= 3 and <= 24
               && username.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_')
               && request.Password.Length is >= 12 and <= 128
               && Encoding.UTF8.GetByteCount(request.Password) <= 256;
    }

    public static byte[] CreateSalt() => RandomNumberGenerator.GetBytes(16);

    public static byte[] Hash(string password, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);

    public static bool Verify(string password, byte[] salt, byte[] passwordHash) =>
        CryptographicOperations.FixedTimeEquals(Hash(password, salt), passwordHash);
}
