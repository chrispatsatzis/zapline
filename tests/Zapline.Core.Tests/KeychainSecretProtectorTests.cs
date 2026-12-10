using System.Runtime.Versioning;
using System.Security.Cryptography;
using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class KeychainSecretProtectorTests
{
    private static byte[] NewKey() => RandomNumberGenerator.GetBytes(32);

    private static string Altered(string blob, Index at)
    {
        var bytes = Convert.FromBase64String(blob);
        bytes[at] ^= 1;
        return Convert.ToBase64String(bytes);
    }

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

        Assert.Throws<SecretsUnavailableException>(() => protector.Unprotect(blob));
        Assert.Equal("s3cret", protector.Unprotect(blob)); // asks again, gets it
        Assert.Equal("s3cret", protector.Unprotect(blob)); // cached: no third keychain call
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Unprotect_Throws_CryptographicException_ForEveryFailure()
    {
        var key = NewKey();
        var blob = new KeychainSecretProtector(_ => key).Protect("s3cret");
        var sameKey = new KeychainSecretProtector(_ => key);

        Assert.ThrowsAny<CryptographicException>(() => new KeychainSecretProtector(_ => NewKey()).Unprotect(blob)); // another key
        Assert.ThrowsAny<CryptographicException>(() => new KeychainSecretProtector(_ => null).Unprotect(blob)); // no key at all
        Assert.ThrowsAny<CryptographicException>(() => sameKey.Unprotect(Altered(blob, ^1))); // ciphertext changed
        Assert.ThrowsAny<CryptographicException>(() => sameKey.Unprotect(Altered(blob, 1)));  // nonce changed
        Assert.ThrowsAny<CryptographicException>(() => sameKey.Unprotect(Altered(blob, 0)));  // another format version
        Assert.ThrowsAny<CryptographicException>(() => new KeychainSecretProtector(_ => NewKey()).Unprotect("not base64!"));
        Assert.ThrowsAny<CryptographicException>(() => new KeychainSecretProtector(_ => NewKey()).Unprotect("bm90IGRwYXBp")); // short
        Assert.ThrowsAny<CryptographicException>(() => new KeychainSecretProtector(_ => new byte[16]).Protect("x")); // wrong size
    }

    [Fact]
    public void A_DeniedThenAllowedKeychainPrompt_DuringASync_KeepsTheStoredStreamCredentials()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        var key = NewKey();
        var profile = ProfileStoreTests.Xtream();
        var first = ProfileStore.Load(paths, new KeychainSecretProtector(_ => key));
        first.Add(profile, ProfileSecrets.None);
        first.MergeStreamCredentials(profile.Id, [new StreamCredential("a", "1")]);

        // After a restart: the first keychain read is denied, the next one would be allowed. The sync fails instead of
        // starting the stored pairs over with only the new one.
        var calls = 0;
        var deniedOnce = new KeychainSecretProtector(_ => ++calls == 1 ? throw new CryptographicException("denied") : key);
        var store = ProfileStore.Load(paths, deniedOnce);

        Assert.Throws<SecretsUnavailableException>(() => store.MergeStreamCredentials(profile.Id, [new StreamCredential("c", "3")]));
        Assert.Equal([new StreamCredential("a", "1")], store.GetSecrets(profile).StreamCredentials);
    }

    /// <summary>
    /// A keychain read can wait for the user to answer a prompt. Meanwhile the store's lock stays free, so the UI thread can
    /// still read the active source (opening Settings) and doesn't freeze until the prompt is dismissed.
    /// </summary>
    [Theory]
    [InlineData("read secrets")]
    [InlineData("set the guide address")]
    [InlineData("merge stream credentials")]
    [InlineData("update the account")]
    public async Task A_PendingKeychainPrompt_DoesNotBlockReadersOfTheStore(string action)
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        var key = NewKey();
        var profile = ProfileStoreTests.Xtream();
        ProfileStore.Load(paths, new KeychainSecretProtector(_ => key)).Add(profile, new ProfileSecrets(null, "alice", "s3cret"));

        using var asked = new ManualResetEventSlim();
        using var answered = new ManualResetEventSlim();
        var store = ProfileStore.Load(paths, new KeychainSecretProtector(_ =>
        {
            asked.Set();
            answered.Wait(TimeSpan.FromSeconds(30)); // the prompt is on screen until the user answers it
            return key;
        }));

        var pending = Task.Run(() =>
        {
            switch (action)
            {
                case "read secrets": store.GetSecrets(profile); break;
                case "set the guide address": store.SetXmltvUrl(profile.Id, "http://guide.example/x.xml"); break;
                case "merge stream credentials": store.MergeStreamCredentials(profile.Id, [new StreamCredential("a", "1")]); break;
                default: store.Update(profile, new ProfileSecrets(null, "bob", "pw")); break;
            }
        });
        Assert.True(asked.Wait(TimeSpan.FromSeconds(10)), "the keychain was never asked");

        var active = await Task.Run(() => store.Active).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(profile.Id, active?.Id);
        Assert.False(pending.IsCompleted);

        answered.Set();
        await pending.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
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
