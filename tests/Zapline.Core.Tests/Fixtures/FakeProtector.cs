using System.Security.Cryptography;
using System.Text;
using Zapline.Core.Profiles;

namespace Zapline.Core.Tests.Fixtures;

/// <summary>Reversible, non-plaintext "encryption" for Linux tests; can be told to fail like a moved DPAPI blob.</summary>
internal sealed class FakeProtector : ISecretProtector
{
    public bool FailUnprotect { get; set; }

    public string Protect(string plaintext) => "fake:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(new string(plaintext.Reverse().ToArray())));

    public string Unprotect(string protectedText)
    {
        if (FailUnprotect || !protectedText.StartsWith("fake:", StringComparison.Ordinal))
        {
            throw new CryptographicException("Key not valid for use in specified state.");
        }

        return new string(Encoding.UTF8.GetString(Convert.FromBase64String(protectedText[5..])).Reverse().ToArray());
    }
}
