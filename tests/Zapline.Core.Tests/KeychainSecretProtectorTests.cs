using System.Runtime.Versioning;
using System.Security.Cryptography;
using Zapline.Core.Profiles;

namespace Zapline.Core.Tests;

public sealed class KeychainSecretProtectorTests
{
    private static byte[] NewKey() => RandomNumberGenerator.GetBytes(32);

    [Fact]
    public void RoundTrips_WithoutPlaintext_AndANewNonceEachTime()
    {
        var key = NewKey();
        var protector = new KeychainSecretProtector(_ => key);

        var first = protector.Protect("s3cret ünïcode");
        var second = protector.Protect("s3cret ünïcode");

        Assert.DoesNotContain("s3cret", first);
        Assert.NotEqual(first, second);
        Assert.Equal("s3cret ünïcode", protector.Unprotect(first));
        Assert.Equal("s3cret ünïcode", new KeychainSecretProtector(_ => key).Unprotect(second));
        Assert.Equal(string.Empty, protector.Unprotect(protector.Protect(string.Empty)));
    }

    [Fact]
    public void Protect_CreatesTheKey_Unprotect_OnlyReadsIt()
    {
        var asked = new List<bool>();
        var key = NewKey();
        var writer = new KeychainSecretProtector(create => { asked.Add(create); return key; });
        var blob = writer.Protect("x");
        writer.Protect("y");

        Assert.Equal([true], asked); // read once per process, then cached

        var reader = new KeychainSecretProtector(create => { asked.Add(create); return key; });
        reader.Unprotect(blob);
        Assert.Equal([true, false], asked);
    }

    [Fact]
    public void A_FailedKeychainRead_IsNotRemembered_AndTheKeyIsKeptOnceRead()
    {
        var key = NewKey();
        var blob = new KeychainSecretProtector(_ => key).Protect("s3cret");
        var calls = 0;
        var protector = new KeychainSecretProtector(_ => ++calls switch
        {
            1 => throw new CryptographicException("denied"), // a cancelled prompt or a locked keychain
            2 => key,
            _ => throw new CryptographicException("asked again after the key was read"),
        });

        Assert.ThrowsAny<CryptographicException>(() => protector.Unprotect(blob));
        Assert.Equal("s3cret", protector.Unprotect(blob)); // asks again, gets it
        Assert.Equal("s3cret", protector.Unprotect(blob)); // cached: no third keychain call
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Unprotect_Throws_CryptographicException_ForEveryFailure()
    {
        var blob = new KeychainSecretProtector(_ => NewKey()).Protect("s3cret");
        var bytes = Convert.FromBase64String(blob);
        bytes[^1] ^= 1;
        var tampered = Convert.ToBase64String(bytes);

        Assert.ThrowsAny<CryptographicException>(() => new KeychainSecretProtector(_ => NewKey()).Unprotect(blob)); // another key
        Assert.ThrowsAny<CryptographicException>(() => new KeychainSecretProtector(_ => null).Unprotect(blob)); // no key at all
        Assert.ThrowsAny<CryptographicException>(() => new KeychainSecretProtector(_ => NewKey()).Unprotect(tampered));
        Assert.ThrowsAny<CryptographicException>(() => new KeychainSecretProtector(_ => NewKey()).Unprotect("not base64!"));
        Assert.ThrowsAny<CryptographicException>(() => new KeychainSecretProtector(_ => NewKey()).Unprotect("bm90IGRwYXBp")); // short
        Assert.ThrowsAny<CryptographicException>(() => new KeychainSecretProtector(_ => new byte[16]).Protect("x")); // wrong size
    }

    [Fact]
    [SupportedOSPlatform("macos")] // skipped elsewhere: xunit calls it, the guard below leaves
    public void Keychain_RoundTrip_OnMacOS()
    {
        // Not on CI: a runner's keychain may be locked, and a keychain prompt would hang the run.
        Assert.SkipUnless(
            OperatingSystem.IsMacOS() && !string.Equals(Environment.GetEnvironmentVariable("CI"), "true", StringComparison.OrdinalIgnoreCase),
            "Needs an unlocked macOS login keychain");

        const string service = "Zapline.Tests";
        var account = "settings-key-" + Guid.NewGuid().ToString("N");
        try
        {
            Assert.Null(MacKeychain.Read(service, account));
            var blob = new KeychainSecretProtector(create => MacKeychain.GetOrCreateKey(service, account, 32, create)).Protect("s3cret");

            // A new protector (as after a restart) finds the same key in the keychain.
            var reader = new KeychainSecretProtector(create => MacKeychain.GetOrCreateKey(service, account, 32, create));
            Assert.Equal("s3cret", reader.Unprotect(blob));
            Assert.Equal(32, MacKeychain.Read(service, account)!.Length);
        }
        finally
        {
            MacKeychain.Delete(service, account);
        }

        Assert.Null(MacKeychain.Read(service, account));
        Assert.ThrowsAny<CryptographicException>(() =>
            new KeychainSecretProtector(create => MacKeychain.GetOrCreateKey(service, account, 32, create)).Unprotect(
                new KeychainSecretProtector(_ => NewKey()).Protect("s3cret")));
    }
}
