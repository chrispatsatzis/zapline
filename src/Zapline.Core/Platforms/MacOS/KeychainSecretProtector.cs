using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;

namespace Zapline.Core.Profiles;

/// <summary>
/// macOS counterpart of <see cref="DpapiSecretProtector"/>: AES-256-GCM, with a random key kept in the user's login keychain
/// (a generic password, service "Zapline", account "settings-key"). Base64 in settings.json, like DPAPI's output: a copied
/// settings.json is useless without the keychain it came from. Unprotect throws CryptographicException when the key is gone
/// or access to it was denied (<see cref="SecretsUnavailableException"/>), which ProfileStore turns into "credentials
/// needed".
/// </summary>
public sealed class KeychainSecretProtector : ISecretProtector
{
    private const string Service = "Zapline";
    private const string Account = "settings-key";

    private const byte Version = 1;
    private const int KeySize = 32;
    private const int NonceSize = 12; // AesGcm.NonceByteSizes.MaxSize
    private const int TagSize = 16;   // AesGcm.TagByteSizes.MaxSize
    private static readonly byte[] AssociatedData = "Zapline.Profile.v1"u8.ToArray();

    private readonly Func<bool, byte[]?> _loadKey;
    private readonly Lock _gate = new();
    private byte[]? _key;

    [SupportedOSPlatform("macos")]
    public KeychainSecretProtector()
        : this(create => MacKeychain.GetOrCreateKey(Service, Account, KeySize, create))
    {
    }

    /// <param name="loadKey">Returns the key (creating it when asked to and there is none), or null when there is none.</param>
    internal KeychainSecretProtector(Func<bool, byte[]?> loadKey) => _loadKey = loadKey;

    public string Protect(string plaintext)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        var key = Key(create: true) ?? throw new CryptographicException("The keychain returned no settings key.");
        var data = Encoding.UTF8.GetBytes(plaintext);
        var output = new byte[1 + NonceSize + TagSize + data.Length];
        output[0] = Version;
        var nonce = output.AsSpan(1, NonceSize);
        RandomNumberGenerator.Fill(nonce);
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, data, output.AsSpan(1 + NonceSize + TagSize), output.AsSpan(1 + NonceSize, TagSize), AssociatedData);
        return Convert.ToBase64String(output);
    }

    /// <summary>Reads the key now, or creates it when there is none, so Protect and Unprotect don't touch the keychain later.</summary>
    public void Prepare() => _ = Key(create: true);

    public string Unprotect(string protectedText)
    {
        ArgumentNullException.ThrowIfNull(protectedText);
        byte[] input;
        try
        {
            input = Convert.FromBase64String(protectedText);
        }
        catch (FormatException ex)
        {
            throw new CryptographicException("Protected value is not valid base64.", ex);
        }

        if (input.Length < 1 + NonceSize + TagSize || input[0] != Version)
        {
            throw new CryptographicException("Protected value is not in a format this protector wrote.");
        }

        var key = Key(create: false) ?? throw new CryptographicException("There is no Zapline settings key in the keychain.");
        var plaintext = new byte[input.Length - 1 - NonceSize - TagSize];
        using var aes = new AesGcm(key, TagSize);
        // A wrong key or altered bytes throw AuthenticationTagMismatchException, a CryptographicException.
        aes.Decrypt(input.AsSpan(1, NonceSize), input.AsSpan(1 + NonceSize + TagSize), input.AsSpan(1 + NonceSize, TagSize), plaintext, AssociatedData);
        return Encoding.UTF8.GetString(plaintext);
    }

    /// <summary>
    /// One keychain read per process: every read of an item the app didn't create can prompt the user. Unlike DPAPI's, a
    /// keychain failure can be temporary (a denied prompt, a locked keychain), so failures are never remembered, and only
    /// "no such item" makes a new key (MacKeychain.GetOrCreateKey). A failed read throws
    /// <see cref="SecretsUnavailableException"/>, which ProfileStore's "can't decrypt, start over" path
    /// (MergeStreamCredentials) doesn't take: otherwise a denied prompt followed by an allowed one would replace the stored
    /// values. Once read, the key stays cached for the process.
    /// </summary>
    private byte[]? Key(bool create)
    {
        lock (_gate)
        {
            if (_key is null)
            {
                byte[]? key;
                try
                {
                    key = _loadKey(create);
                }
                catch (CryptographicException ex)
                {
                    throw new SecretsUnavailableException(ex.Message, ex);
                }

                if (key is { Length: not KeySize })
                {
                    throw new CryptographicException($"The keychain's settings key is {key.Length} bytes, not {KeySize}.");
                }

                _key = key;
            }

            return _key;
        }
    }
}
