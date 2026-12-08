using Zapline.Player.Mpv;

namespace Zapline.Player.Tests.Mpv;

public sealed class MpvLibraryTests
{
    [Fact]
    public void MacOS_LooksBesideTheApp_ThenInTheBundle_ThenInHomebrew()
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
                "libmpv.2.dylib",
            ],
            candidates);
    }

    [Fact]
    public void Windows_KeepsTheDefaultProbing()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "Windows search order");

        Assert.Empty(MpvLibrary.Candidates(@"C:\Zapline\current\"));
    }
}
