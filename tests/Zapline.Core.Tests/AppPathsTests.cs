using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class AppPathsTests
{
    [Fact]
    public void Installed_UsesAppDataZapline()
    {
        using var dir = new TempDir();
        var appDir = Directory.CreateDirectory(Path.Combine(dir.Path, "Zapline", "current")).FullName;
        var appData = Path.Combine(dir.Path, "Roaming");

        var paths = AppPaths.Resolve(appDir, appData);

        Assert.False(paths.IsPortable);
        Assert.Equal(Path.Combine(appData, "Zapline"), paths.DataRoot);
    }

    [Theory]
    [InlineData(".portable")]
    [InlineData("portable.txt")]
    public void PortableMarkerInPackageRoot_UsesDataFolderBesideCurrent(string marker)
    {
        using var dir = new TempDir();
        var packageRoot = Directory.CreateDirectory(Path.Combine(dir.Path, "ZaplinePortable")).FullName;
        var appDir = Directory.CreateDirectory(Path.Combine(packageRoot, "current")).FullName;
        File.WriteAllText(Path.Combine(packageRoot, marker), "");

        var paths = AppPaths.Resolve(appDir, Path.Combine(dir.Path, "Roaming"));

        Assert.True(paths.IsPortable);
        Assert.Equal(Path.Combine(packageRoot, "data"), paths.DataRoot);
    }

    [Fact]
    public void DerivedPaths_AreUnderDataRoot()
    {
        var paths = new AppPaths("/data", IsPortable: false);

        Assert.Equal(Path.Combine("/data", "settings.json"), paths.SettingsFile);
        Assert.Equal(Path.Combine("/data", "profiles", "abc.db"), paths.ProfileDatabase("abc"));
        Assert.Equal(Path.Combine("/data", "cache", "images"), paths.ImageCache);
        Assert.Equal(Path.Combine("/data", "logs"), paths.Logs);
    }

    [Fact]
    public void ShaderCache_IsUnderCache_ForInstalledAndPortableRoots()
    {
        Assert.Equal(Path.Combine("/data", "cache", "shaders"), new AppPaths("/data", IsPortable: false).ShaderCache);

        using var dir = new TempDir();
        var packageRoot = Directory.CreateDirectory(Path.Combine(dir.Path, "ZaplinePortable")).FullName;
        var appDir = Directory.CreateDirectory(Path.Combine(packageRoot, "current")).FullName;
        File.WriteAllText(Path.Combine(packageRoot, "portable.txt"), "");
        var portable = AppPaths.Resolve(appDir, Path.Combine(dir.Path, "Roaming"));
        Assert.Equal(Path.Combine(packageRoot, "data", "cache", "shaders"), portable.ShaderCache);
    }

    [Fact]
    public void EnsureCreated_CreatesFolders()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(Path.Combine(dir.Path, "root"), IsPortable: false);

        paths.EnsureCreated();

        Assert.True(Directory.Exists(Path.Combine(paths.DataRoot, "profiles")));
        Assert.True(Directory.Exists(paths.ImageCache));
        Assert.True(Directory.Exists(paths.ShaderCache));
        Assert.True(Directory.Exists(paths.Logs));
    }
}
