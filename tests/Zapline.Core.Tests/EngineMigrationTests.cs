using Zapline.Core.Engine;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class EngineMigrationTests
{
    private static readonly EngineLock Pins = EngineLock.Parse(File.ReadAllText(RepoFiles.Path("lib/libmpv.lock.json")));

    private static (string App, EngineLocation Location) Package(TempDir dir)
    {
        var root = Directory.CreateDirectory(Path.Combine(dir.Path, "Zapline")).FullName;
        File.WriteAllText(Path.Combine(root, "Update.exe"), "");
        var app = Directory.CreateDirectory(Path.Combine(root, "current")).FullName;
        return (app, EngineLocation.Resolve(app));
    }

    private static void Put(string folder, EnginePin pin, string? stamp)
    {
        File.WriteAllText(Path.Combine(folder, pin.DllName), "dll " + pin.DllName);
        if (stamp is not null)
        {
            File.WriteAllText(Path.Combine(folder, pin.StampName), stamp + "\r\n");
        }
    }

    [Fact]
    public void Preview3Engine_MovesIntoEngineFolder()
    {
        using var dir = new TempDir();
        var (app, location) = Package(dir);
        Put(app, Pins.Libmpv, Pins.Libmpv.Sha256.ToUpperInvariant());
        Put(app, Pins.VulkanLoader, Pins.VulkanLoader.Sha256);

        Assert.Equal(2, EngineMigration.MoveFromAppFolder(app, location, Pins));

        Assert.True(EngineState.IsInstalled(location.Directory, Pins));
        Assert.False(File.Exists(Path.Combine(app, "libmpv-2.dll")));
        Assert.False(File.Exists(Path.Combine(app, "vulkan-1.sha256")));
        Assert.Equal("dll libmpv-2.dll", File.ReadAllText(Path.Combine(location.Directory, "libmpv-2.dll")));
    }

    [Fact]
    public void StaleOrUnstampedDlls_StayWhereTheyAre()
    {
        using var dir = new TempDir();
        var (app, location) = Package(dir);
        Put(app, Pins.Libmpv, new string('0', 64)); // an older lock's archive
        Put(app, Pins.VulkanLoader, stamp: null);

        Assert.Equal(0, EngineMigration.MoveFromAppFolder(app, location, Pins));

        Assert.True(File.Exists(Path.Combine(app, "libmpv-2.dll")));
        Assert.True(File.Exists(Path.Combine(app, "vulkan-1.dll")));
        Assert.False(EngineState.IsInstalled(location.Directory, Pins));
    }

    [Fact]
    public void AnInstalledEngine_IsNotReplaced()
    {
        using var dir = new TempDir();
        var (app, location) = Package(dir);
        Directory.CreateDirectory(location.Directory);
        Put(location.Directory, Pins.Libmpv, Pins.Libmpv.Sha256);
        File.WriteAllText(Path.Combine(location.Directory, "libmpv-2.dll"), "the engine's own");
        Put(app, Pins.Libmpv, Pins.Libmpv.Sha256);

        EngineMigration.MoveFromAppFolder(app, location, Pins);

        Assert.Equal("the engine's own", File.ReadAllText(Path.Combine(location.Directory, "libmpv-2.dll")));
    }

    [Fact]
    public void DevFolder_IsLeftAlone()
    {
        using var dir = new TempDir();
        var app = Directory.CreateDirectory(Path.Combine(dir.Path, "net10.0")).FullName;
        Put(app, Pins.Libmpv, Pins.Libmpv.Sha256);

        Assert.Equal(0, EngineMigration.MoveFromAppFolder(app, EngineLocation.Resolve(app), Pins));
        Assert.True(File.Exists(Path.Combine(app, "libmpv-2.dll")));
    }

    [Fact]
    public void Installed_NeedsBothDllsAndMatchingStamps()
    {
        using var dir = new TempDir();
        Put(dir.Path, Pins.Libmpv, Pins.Libmpv.Sha256);
        Assert.False(EngineState.IsInstalled(dir.Path, Pins)); // no Vulkan loader yet
        Put(dir.Path, Pins.VulkanLoader, Pins.VulkanLoader.Sha256);
        Assert.True(EngineState.IsInstalled(dir.Path, Pins));
        File.WriteAllText(Path.Combine(dir.Path, "libmpv.sha256"), new string('1', 64));
        Assert.False(EngineState.IsInstalled(dir.Path, Pins)); // a release that pins a new libmpv
    }

    [Fact]
    public void Reset_ForgetsTheStampsOnly()
    {
        using var dir = new TempDir();
        Put(dir.Path, Pins.Libmpv, Pins.Libmpv.Sha256);
        Put(dir.Path, Pins.VulkanLoader, Pins.VulkanLoader.Sha256);

        EngineState.Reset(dir.Path, Pins);
        EngineState.Reset(Path.Combine(dir.Path, "missing"), Pins); // no folder: still no exception

        Assert.False(EngineState.IsInstalled(dir.Path, Pins));
        Assert.True(File.Exists(Path.Combine(dir.Path, "libmpv-2.dll")));
        Assert.True(File.Exists(Path.Combine(dir.Path, "vulkan-1.dll")));
        Assert.False(File.Exists(Path.Combine(dir.Path, "libmpv.sha256")));
    }
}
