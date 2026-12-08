using Zapline.Player.Mpv;

namespace Zapline.Player.Tests.Mpv;

public sealed class MpvLibraryTests
{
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
