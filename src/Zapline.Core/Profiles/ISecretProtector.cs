namespace Zapline.Core.Profiles;

/// <summary>Encrypts secrets for settings.json. Unprotect throws CryptographicException when it can't decrypt.</summary>
public interface ISecretProtector
{
    string Protect(string plaintext);

    string Unprotect(string protectedText);
}
