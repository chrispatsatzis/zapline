using System.Reflection;
using Avalonia.Headless.XUnit;
using Zapline.App.ViewModels;
using Zapline.Core.Models;
using Zapline.Core.Profiles;

namespace Zapline.App.Tests;

/// <summary>Re-entering credentials repairs a source whose saved secrets can't be decrypted (moved portable folder).</summary>
public sealed class CredentialRepairTests
{
    /// <summary>What a portable folder moved to another PC looks like: every DPAPI blob of the profile is unreadable.</summary>
    private static void CorruptEveryProtectedField(ProfileStore store, string id)
    {
        var file = typeof(ProfileStore).GetField("_file", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(store)!;
        var profiles = (System.Collections.IEnumerable)file.GetType().GetProperty("Profiles")!.GetValue(file)!;
        foreach (var p in profiles)
        {
            if ((string)p.GetType().GetProperty("Id")!.GetValue(p)! != id)
            {
                continue;
            }

            foreach (var prop in p.GetType().GetProperties().Where(x => x.Name.StartsWith("Protected", StringComparison.Ordinal)))
            {
                if (prop.GetValue(p) is not null)
                {
                    prop.SetValue(p, "fake:!!not-base64!!");
                }
            }
        }
    }

    /// <summary>
    /// F-I1: an Xtream source with a custom guide address, moved to another PC. The user types the account again in Settings → Edit.
    /// After Save the source must be readable again (the sync and playback call GetSecrets first).
    /// </summary>
    [AvaloniaFact]
    public async Task RepairingUnreadableCredentials_WithAGuideAddressSet_MakesTheSourceReadableAgain()
    {
        var (lib, page, xtream) = await SettingsViewModelTests.Open();
        using var _l = lib;
        var secrets = lib.Cat.Store.GetSecrets(xtream);
        lib.Cat.Store.Update(lib.Cat.Store.Profiles.Single(p => p.Id == xtream.Id), secrets with { XmltvUrl = "http://guide.test/epg.xml?username=u&password=p" });
        CorruptEveryProtectedField(lib.Cat.Store, xtream.Id);

        await page.RefreshAsync();
        var row = page.Sources.Single(s => s.Id == xtream.Id);
        row.EditCommand.Execute(null);
        row.Editor!.Username = "new-user";
        row.Editor.Password = "new-pass";
        await row.Editor.SaveCommand.ExecuteAsync(null);
        Assert.Null(row.Editor?.Error);

        var ex = Record.Exception(() => lib.Cat.Store.GetSecrets(xtream));
        Assert.Null(ex);
        Assert.Equal("Saved. Enter the guide address again in Settings → Guide.", page.Message);
    }

    /// <summary>F-I1 (M3U link): the playlist's stream credentials are kept the same way.</summary>
    [AvaloniaFact]
    public async Task RepairingUnreadableCredentials_OfAnM3uLinkWithStreamCredentials_MakesTheSourceReadableAgain()
    {
        var (lib, page, _) = await SettingsViewModelTests.Open();
        using var _l = lib;
        var m3u = new Profile(ProfileStore.NewId(), "My link", SourceKind.M3uUrl, null, null, Profile.DefaultUserAgent, LiveFormat.Ts, 24);
        lib.Cat.Store.Add(m3u, new ProfileSecrets("http://list.test/get.php?username=u&password=p", null, null, [new StreamCredential("u", "p")]));
        CorruptEveryProtectedField(lib.Cat.Store, m3u.Id);

        await page.RefreshAsync();
        var row = page.Sources.Single(s => s.Id == m3u.Id);
        row.EditCommand.Execute(null);
        row.Editor!.M3uUrl = "http://list.test/get.php?username=u2&password=p2";
        await row.Editor.SaveCommand.ExecuteAsync(null);
        Assert.Null(row.Editor?.Error);

        var ex = Record.Exception(() => lib.Cat.Store.GetSecrets(m3u));
        Assert.Null(ex);
    }

    [AvaloniaFact]
    public async Task RepairingAnM3uFileSource_ClearsTheUnreadableBlobs()
    {
        var (lib, page, _) = await SettingsViewModelTests.Open();
        using var _l = lib;
        var file = Path.Combine(Path.GetTempPath(), "zapline-repair-" + Guid.NewGuid().ToString("N") + ".m3u");
        await File.WriteAllTextAsync(file, "#EXTM3U\n");
        try
        {
            var m3u = new Profile(ProfileStore.NewId(), "My file", SourceKind.M3uFile, file, null, Profile.DefaultUserAgent, LiveFormat.Ts, 24);
            lib.Cat.Store.Add(m3u, new ProfileSecrets(null, null, null, [new StreamCredential("u", "p")], "http://guide.test/epg.xml"));
            CorruptEveryProtectedField(lib.Cat.Store, m3u.Id);

            await page.RefreshAsync();
            var row = page.Sources.Single(s => s.Id == m3u.Id);
            row.EditCommand.Execute(null);
            await row.Editor!.SaveCommand.ExecuteAsync(null);
            Assert.Null(row.Editor?.Error);

            Assert.Null(Record.Exception(() => lib.Cat.Store.GetSecrets(m3u)));
            Assert.Equal("Saved. Enter the guide address again in Settings → Guide.", page.Message);
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>
    /// macOS: the first keychain prompt during Save is denied, the next one would be allowed. Renaming a file source must not
    /// clear its stream credentials and guide address, which a refusal that holds only for now says nothing about.
    /// </summary>
    [AvaloniaFact]
    public async Task RenamingAnM3uFileSource_WhileTheKeychainRefusesForNow_KeepsItsSecrets()
    {
        var (lib, page, _) = await SettingsViewModelTests.Open();
        using var _l = lib;
        var file = Path.Combine(Path.GetTempPath(), "zapline-repair-" + Guid.NewGuid().ToString("N") + ".m3u");
        await File.WriteAllTextAsync(file, "#EXTM3U\n");
        try
        {
            var m3u = new Profile(ProfileStore.NewId(), "My file", SourceKind.M3uFile, file, null, Profile.DefaultUserAgent, LiveFormat.Ts, 24);
            lib.Cat.Store.Add(m3u, new ProfileSecrets(null, null, null, [new StreamCredential("u", "p")], "http://guide.test/epg.xml"));

            await page.RefreshAsync();
            var row = page.Sources.Single(s => s.Id == m3u.Id);
            row.EditCommand.Execute(null);
            row.Editor!.Name = "Renamed file";
            lib.Cat.Protector.DenyNext = 1;
            await row.Editor.SaveCommand.ExecuteAsync(null);
            Assert.Null(row.Editor?.Error);

            Assert.Equal("Renamed file", lib.Cat.Store.Profiles.Single(p => p.Id == m3u.Id).Name);
            var kept = lib.Cat.Store.GetSecrets(m3u);
            Assert.Equal([new StreamCredential("u", "p")], kept.StreamCredentials);
            Assert.Equal("http://guide.test/epg.xml", kept.XmltvUrl);
            Assert.NotEqual("Saved. Enter the guide address again in Settings → Guide.", page.Message);
        }
        finally
        {
            File.Delete(file);
        }
    }

    /// <summary>Typed credentials are merged with the stored ones, so a refusal for now saves nothing and says why.</summary>
    [AvaloniaFact]
    public async Task SavingTypedCredentials_WhileTheKeychainRefusesForNow_SavesNothing()
    {
        var (lib, page, xtream) = await SettingsViewModelTests.Open();
        using var _l = lib;
        var row = page.Sources.Single(s => s.Id == xtream.Id);
        row.EditCommand.Execute(null);
        row.Editor!.Name = "Renamed";
        row.Editor.Password = "new-pass";
        lib.Cat.Protector.DenyNext = 1;
        await row.Editor.SaveCommand.ExecuteAsync(null);

        Assert.Equal(SettingsViewModel.KeychainUnavailableText, row.Editor?.Error);
        Assert.Equal("My Xtream", lib.Cat.Store.Profiles.Single(p => p.Id == xtream.Id).Name);
        Assert.Equal(SettingsViewModelTests.Password, lib.Cat.Store.GetSecrets(xtream).XtreamPassword);
    }
}
