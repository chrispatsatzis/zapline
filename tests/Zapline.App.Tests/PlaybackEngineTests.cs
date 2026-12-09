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

        // A preview.3 install: the DLLs and stamps sit in current\ and move into engine\.
        foreach (var pin in Pins.Pins)
        {
            File.WriteAllText(Path.Combine(app, pin.DllName), "x");
            File.WriteAllText(Path.Combine(app, pin.StampName), pin.Sha256);
        }

        Assert.True(PlaybackEngine.Prepare(app, Pins, _ => { }).IsReady);
        Assert.False(File.Exists(Path.Combine(app, "libmpv-2.dll")));
    }
}
