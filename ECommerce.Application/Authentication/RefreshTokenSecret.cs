using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace ECommerce.Application.Authentication;

/// <summary>Creates refresh tokens and the hashes under which they are stored.</summary>
public static class RefreshTokenSecret
{
    private const int SizeInBytes = 32;

    public static string Create() =>
        Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(SizeInBytes));

    // A plain hash is enough: the input is 256 random bits, not a password.
    public static byte[] Hash(string token) =>
        SHA256.HashData(Encoding.UTF8.GetBytes(token));
}
