using System.Text;
using Zapline.Core.Profiles;

namespace Zapline.App.Tests;

internal sealed class FakeProtector : ISecretProtector
{
    public string Protect(string plaintext) => "fake:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plaintext)).Replace('=', '~');

    public string Unprotect(string protectedText) =>
        Encoding.UTF8.GetString(Convert.FromBase64String(protectedText[5..].Replace('~', '=')));
}
