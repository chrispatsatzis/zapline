namespace Zapline.Core.Profiles;

public static class SecretProtectors
{
    /// <summary>Spec §4.7: DPAPI on Windows, the login keychain on macOS.</summary>
    public static ISecretProtector ForCurrentPlatform()
    {
        if (OperatingSystem.IsMacOS())
        {
            return new KeychainSecretProtector();
        }

        if (OperatingSystem.IsWindows())
        {
            return new DpapiSecretProtector();
        }

        throw new PlatformNotSupportedException("Zapline protects saved passwords with DPAPI (Windows) or the keychain (macOS).");
    }
}
