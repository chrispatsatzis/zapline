using System.Security.Cryptography;
using System.Text;

namespace Zapline.Core.Profiles;

/// <summary>Spec §4.7: Windows DPAPI, CurrentUser scope, with an app-specific entropy. Base64 in settings.json.</summary>
public sealed class DpapiSecretProtector : ISecretProtector
{
    private static readonly byte[] Entropy = "Zapline.Profile.v1"u8.ToArray();

    public string Protect(string plaintext)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("DPAPI is Windows-only.");
        }

        return Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plaintext), Entropy, DataProtectionScope.CurrentUser));
    }

    public string Unprotect(string protectedText)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("DPAPI is Windows-only.");
        }

        byte[] data;
        try
        {
            data = Convert.FromBase64String(protectedText);
        }
        catch (FormatException ex)
        {
            throw new CryptographicException("Protected value is not valid base64.", ex);
        }

        return Encoding.UTF8.GetString(ProtectedData.Unprotect(data, Entropy, DataProtectionScope.CurrentUser));
    }
}
