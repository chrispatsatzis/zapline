using System.Security.Cryptography;

namespace Zapline.Core.Profiles;

/// <summary>Encrypts secrets for settings.json. Unprotect throws CryptographicException when it can't decrypt.</summary>
public interface ISecretProtector
{
    string Protect(string plaintext);

    string Unprotect(string protectedText);
}

/// <summary>
/// The protector couldn't reach its key right now (a denied keychain prompt, a locked keychain). Unlike a wrong key or
/// altered data, a later attempt can succeed, so nothing stored may be discarded because of it.
/// </summary>
public sealed class SecretsUnavailableException(string message, Exception inner) : CryptographicException(message, inner);
