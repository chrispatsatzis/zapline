using Zapline.Core.Engine;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class EngineLocationTests
{
    [Fact]
    public void VelopackPackage_UsesEngineBesideCurrent()
    {
        using var dir = new TempDir();
        var root = Directory.CreateDirectory(Path.Combine(dir.Path, "Zapline")).FullName;
        var app = Directory.CreateDirectory(Path.Combine(root, "current")).FullName;
        File.WriteAllText(Path.Combine(root, "Update.exe"), "");

        var location = EngineLocation.Resolve(app);

        Assert.True(location.IsPackaged);
        Assert.Equal(Path.Combine(root, "engine"), location.Directory);
        Assert.Equal(location, EngineLocation.Resolve(app + Path.DirectorySeparatorChar));
    }

    [Theory]
    [InlineData("current", false)] // a folder named current, but no Update.exe beside it
    [InlineData("net10.0", true)]  // bin\Release\net10.0 with an Update.exe one level up must still not count
    [InlineData("Zapline", false)] // C:\dev\zapline-out\Zapline
    public void AnythingElse_UsesTheAppFolder(string appName, bool updateExeInParent)
    {
        using var dir = new TempDir();
        var app = Directory.CreateDirectory(Path.Combine(dir.Path, "out", appName)).FullName;
        if (updateExeInParent)
        {
            File.WriteAllText(Path.Combine(dir.Path, "out", "Update.exe"), "");
        }

        var location = EngineLocation.Resolve(app);

        Assert.False(location.IsPackaged);
        Assert.Equal(app, location.Directory);
    }

    [Fact]
    public void MacApp_UsesEngineInTheDataFolder()
    {
        const string data = "/Users/u/Library/Application Support/Zapline";

        var location = EngineLocation.ResolveMacOS("/Applications/Zapline.app/Contents/MacOS/", data);

        Assert.True(location.IsPackaged);
        Assert.Equal(Path.Combine(data, "engine"), location.Directory);
    }

    [Theory]
    [InlineData("/repo/src/Zapline.App/bin/Release/net10.0")] // dotnet run, the tests
    [InlineData("/tmp/Zapline/Contents/MacOS")]                // the layout, but not inside a .app
    public void MacSourceBuild_UsesTheAppFolder(string app)
    {
        var location = EngineLocation.ResolveMacOS(app, "/data");

        Assert.False(location.IsPackaged);
        Assert.Equal(Path.GetFullPath(app), location.Directory);
    }
}
