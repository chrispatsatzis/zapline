using System.Security.Cryptography;
using System.Text;
using Zapline.Core.Profiles;

namespace Zapline.App.Tests;

internal sealed class FakeProtector : ISecretProtector
{
    /// <summary>How many of the next calls fail the way a denied keychain prompt does (macOS), before access is allowed again.</summary>
    public int DenyNext { get; set; }

    public string Protect(string plaintext)
    {
        Deny();
        return "fake:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext)).Replace('=', '~');
    }

    public string Unprotect(string protectedText)
    {
        Deny();
        return Encoding.UTF8.GetString(Convert.FromBase64String(protectedText[5..].Replace('~', '=')));
    }

    public void Prepare() => Deny();

    private void Deny()
    {
        if (DenyNext > 0)
        {
            DenyNext--;
            throw new SecretsUnavailableException("denied", new CryptographicException("OSStatus -128, the request was cancelled."));
        }
    }
}
