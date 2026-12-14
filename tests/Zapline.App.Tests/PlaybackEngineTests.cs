using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Zapline.Core.Engine;

namespace Zapline.App.Tests;

public sealed class PlaybackEngineTests
{
    private static string RepoFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Zapline.slnx")))
            {
                return Path.Combine(dir.FullName, relative);
            }
        }

        throw new InvalidOperationException("Zapline.slnx not found");
    }

    private static readonly EngineLock Pins = EngineLock.Parse(File.ReadAllText(RepoFile(Path.Combine("lib", "libmpv.lock.json"))));

    private static string TempDir() => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "zapline-engine-tests", Guid.NewGuid().ToString("N"))).FullName;

    [Fact]
    public void EmbeddedLock_IsTheRepoLock() => Assert.Equal(Pins, PlaybackEngine.LoadLock());

    [Fact]
    public void DevFolder_IsReady_AndNeverBindsTheLoader()
    {
        var app = Directory.CreateDirectory(Path.Combine(TempDir(), "net10.0")).FullName;
        string? bound = null;

        var engine = PlaybackEngine.Prepare(app, Pins, d => bound = d);

        Assert.False(engine.Location.IsPackaged);
        Assert.True(engine.IsReady);
        Assert.Null(bound);
    }

    [Fact]
    public void Package_BindsEngineFolder_AndIsReadyOnlyWhenStamped()
    {
        var root = TempDir();
        File.WriteAllText(Path.Combine(root, "Update.exe"), "");
        var app = Directory.CreateDirectory(Path.Combine(root, "current")).FullName;
        string? bound = null;

        var first = PlaybackEngine.Prepare(app, Pins, d => bound = d);
        Assert.Equal(Path.Combine(root, "engine"), bound);
        Assert.False(first.IsReady);
        Assert.Equal(Pins.Pins, first.Pins);

        // A preview.3 install: the DLLs and stamps sit in current\ and move into engine\.
        foreach (var pin in Pins.Pins)
        {
            File.WriteAllText(Path.Combine(app, pin.DllName), "x");
            File.WriteAllText(Path.Combine(app, pin.StampName), pin.Sha256);
        }

        Assert.True(PlaybackEngine.Prepare(app, Pins, _ => { }).IsReady);
        Assert.False(File.Exists(Path.Combine(app, "libmpv-2.dll")));
    }

    [Fact]
    [SupportedOSPlatform("macos")]
    public void MacApp_BindsTheDataFoldersEngine_OnlyWithAPin_OnAppleSilicon()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS engine");
        var data = TempDir();
        var app = Directory.CreateDirectory(Path.Combine(TempDir(), "Zapline.app", "Contents", "MacOS")).FullName;
        var dev = Directory.CreateDirectory(Path.Combine(TempDir(), "net10.0")).FullName;
        var mac = new EnginePin("libmpv", "https://e.test/m.zip", "m.zip", new string('c', 64), "libmpv.2.dylib", "libmpv.2.dylib",
            "libmpv.sha256", null, EngineArchive.Zip, WholeArchive: true);
        var pinned = Pins with { MacArm64 = mac };
        string? bound = null;

        Assert.Null(MacPlaybackEngine.Prepare(app, data, Pins with { MacArm64 = null }, Architecture.Arm64, d => bound = d));
        Assert.Null(MacPlaybackEngine.Prepare(app, data, pinned, Architecture.X64, d => bound = d));
        Assert.Null(MacPlaybackEngine.Prepare(dev, data, pinned, Architecture.Arm64, d => bound = d));
        Assert.Null(bound);

        var engine = MacPlaybackEngine.Prepare(app, data, pinned, Architecture.Arm64, d => bound = d);
        var folder = Path.Combine(data, "engine");
        Assert.NotNull(engine);
        Assert.Equal(folder, bound);
        Assert.False(engine.IsReady);
        Assert.Equal([mac], engine.Pins);

        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "libmpv.2.dylib"), "x");
        File.WriteAllText(Path.Combine(folder, "libmpv.sha256"), mac.Sha256);
        Assert.True(MacPlaybackEngine.Prepare(app, data, pinned, Architecture.Arm64, _ => { })!.IsReady);
    }
}
