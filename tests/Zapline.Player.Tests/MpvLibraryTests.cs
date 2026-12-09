using Zapline.Player.Mpv;

namespace Zapline.Player.Tests;

/// <summary>
/// Only the pure mapping is tested in-process: <see cref="MpvLibrary.UseDirectory"/> registers a resolver for the whole Player
/// assembly, which would redirect the integration tests' libmpv. The real load is checked on Windows with --check-engine.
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
}
