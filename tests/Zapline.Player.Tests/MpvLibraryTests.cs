using Zapline.Player.Mpv;

namespace Zapline.Player.Tests;

/// <summary>
/// Only the pure mapping is tested in-process: <see cref="MpvLibrary.UseDirectory"/> registers a resolver for the whole Player
/// assembly, which would redirect the integration tests' libmpv. The real load is checked on Windows with --check-engine, and on
/// macOS by the integration tests, which load libmpv through the same resolver as the app.
/// </summary>
public sealed class MpvLibraryTests
{
    [Theory]
    [InlineData("libmpv-2")]
    [InlineData("libmpv-2.dll")]
    public void Libmpv_MapsToTheEngineFolder(string name) =>
        Assert.Equal(Path.Combine("eng", "libmpv-2.dll"), MpvLibrary.PathFor(name, "eng"));

    [Theory]
    [InlineData("user32.dll", "eng")]
    [InlineData("kernel32.dll", "eng")]
    [InlineData("libmpv-2", null)]
    public void EverythingElse_UsesDefaultProbing(string name, string? directory) => Assert.Null(MpvLibrary.PathFor(name, directory));

    [Fact]
    public void MacOS_LooksBesideTheApp_ThenInTheBundle_ThenInHomebrew_AndNeverInTheCurrentDirectory()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS search order");

        var candidates = MpvLibrary.Candidates("/Applications/Zapline.app/Contents/MacOS/");

        Assert.Equal(
            [
                "/Applications/Zapline.app/Contents/MacOS/libmpv.2.dylib",
                "/Applications/Zapline.app/Contents/Frameworks/libmpv.2.dylib",
                "/opt/homebrew/lib/libmpv.2.dylib",
                "/usr/local/lib/libmpv.2.dylib",
                "/opt/local/lib/libmpv.2.dylib",
            ],
            candidates);
    }

    [Fact]
    public void MacOS_ABoundEngineFolder_IsTheOnlyPlace()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS search order");
        const string engine = "/Users/u/Library/Application Support/Zapline/engine";

        Assert.Equal([engine + "/libmpv.2.dylib"], MpvLibrary.Candidates("/Applications/Zapline.app/Contents/MacOS/", engine));
    }

    [Fact]
    public void Windows_KeepsTheDefaultProbing()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows search order");

        Assert.Empty(MpvLibrary.Candidates(@"C:\Zapline\current\"));
    }

    [Fact]
    public void TryLoad_SaysWhyAFoundCopyFailed_OrWhereItLooked()
    {
        Assert.SkipUnless(OperatingSystem.IsMacOS(), "macOS only: elsewhere the default probing finds libmpv");
        var dir = Directory.CreateTempSubdirectory("zapline-mpv-").FullName;
        try
        {
            var broken = Path.Combine(dir, "libmpv.2.dylib");
            File.WriteAllText(broken, "not a library");
            var missing = Path.Combine(dir, "absent", "libmpv.2.dylib");

            Assert.Contains(broken, MpvLibrary.TryLoad([missing, broken])); // the loader's own reason, for the copy that exists
            Assert.Equal($"There is no libmpv in {missing}.", MpvLibrary.TryLoad([missing]));
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }
}
