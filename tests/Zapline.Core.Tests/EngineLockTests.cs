using Zapline.Core.Engine;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class EngineLockTests
{
    private const string Sha = "eab23d8f7ccdc68e09c12372338a23fee8e279e6f74ddccc5b449cf2919ad201";

    [Fact]
    public void RepoLock_HasBothPins()
    {
        var pins = EngineLock.Parse(File.ReadAllText(RepoFiles.Path("lib/libmpv.lock.json")));

        Assert.Equal(EngineArchive.SevenZip, pins.Libmpv.Archive);
        Assert.StartsWith("https://github.com/shinchiro/", pins.Libmpv.Url);
        Assert.Equal("libmpv-2.dll", pins.Libmpv.Entry);
        Assert.Equal("libmpv-2.dll", pins.Libmpv.DllName);
        Assert.Equal("libmpv.sha256", pins.Libmpv.StampName);
        Assert.Equal(Sha, pins.Libmpv.Sha256);
        Assert.Equal("c9df787df3da482524d5156819b5dbd348fc7daa9b93f2d35f5dad234b1eb1ea", pins.Libmpv.DllSha256);

        Assert.Equal(EngineArchive.Zip, pins.VulkanLoader.Archive);
        Assert.EndsWith("/x64/vulkan-1.dll", pins.VulkanLoader.Entry);
        Assert.Equal("vulkan-1.dll", pins.VulkanLoader.DllName);
        Assert.Equal("vulkan-1.sha256", pins.VulkanLoader.StampName);
        Assert.NotNull(pins.VulkanLoader.DllSha256);
        Assert.Equal([pins.Libmpv, pins.VulkanLoader], pins.Pins);
    }

    [Fact]
    public void LoopbackHttp_IsAllowedForTestFeeds() =>
        Assert.Equal("http://127.0.0.1:8797/libmpv.7z", EngineLock.Parse(Lock("http://127.0.0.1:8797/libmpv.7z")).Libmpv.Url);

    [Theory]
    [InlineData("http://example.com/libmpv.7z", "libmpv.7z", Sha)]  // plain http off the machine
    [InlineData("https://example.com/libmpv.7z", "libmpv.tar", Sha)] // unknown archive type
    [InlineData("https://example.com/libmpv.7z", "libmpv.7z", "abc")] // not a SHA-256
    [InlineData("https://example.com/libmpv.7z", "libmpv.7z", "")]   // missing
    public void Malformed_IsRejected(string url, string file, string sha) =>
        Assert.Throws<FormatException>(() => EngineLock.Parse(Lock(url, file, sha)));

    [Fact]
    public void RepoLock_MacPin_IsAWholeArchiveFromThisRepositorysReleases()
    {
        var pins = EngineLock.Parse(File.ReadAllText(RepoFiles.Path("lib/libmpv.lock.json")));

        if (pins.MacArm64 is { } mac) // absent until .github/workflows/macos-libmpv.yml has published one
        {
            Assert.True(mac.WholeArchive);
            Assert.StartsWith("https://github.com/chrispatsatzis/zapline/releases/download/libmpv-macos-", mac.Url);
        }
    }

    [Fact]
    public void MacPin_IsAWholeArchiveZip_OutsideWindowsPins()
    {
        var pins = EngineLock.Parse(MacLock("https://e.test/libmpv-macos-arm64.zip", "libmpv-macos-arm64.zip"));

        var mac = Assert.IsType<EnginePin>(pins.MacArm64);
        Assert.True(mac.WholeArchive);
        Assert.Equal(EngineArchive.Zip, mac.Archive);
        Assert.Equal("libmpv.2.dylib", mac.Entry);
        Assert.Equal("libmpv.2.dylib", mac.DllName);
        Assert.Equal("libmpv.sha256", mac.StampName);
        Assert.Equal([pins.Libmpv, pins.VulkanLoader], pins.Pins);
        Assert.Null(EngineLock.Parse(Lock("https://e.test/a.7z")).MacArm64);
    }

    [Theory]
    [InlineData("https://e.test/libmpv.7z", "libmpv.7z")]  // not a zip
    [InlineData("http://e.test/libmpv.zip", "libmpv.zip")] // plain http off the machine
    public void MalformedMacPin_IsRejected(string url, string file) =>
        Assert.Throws<FormatException>(() => EngineLock.Parse(MacLock(url, file)));

    [Fact]
    public void MissingVulkanLoader_IsRejected() =>
        Assert.Throws<FormatException>(() => EngineLock.Parse($$"""{"url":"https://e.test/a.7z","file":"a.7z","sha256":"{{Sha}}"}"""));

    [Fact]
    public void MacPin_WithAnotherEntry_IsRejected() =>
        Assert.Throws<FormatException>(() => EngineLock.Parse(MacLock("https://e.test/libmpv.zip", "libmpv.zip", ""","entry":"libmpv.dylib" """)));

    private static string MacLock(string url, string file, string extra = "") =>
        Lock("https://e.test/a.7z").TrimEnd()[..^1]
        + $$$""","macosArm64":{"url":"{{{url}}}","file":"{{{file}}}","sha256":"{{{Sha}}}"{{{extra}}}}}""";

    internal static string Lock(string url, string file = "libmpv.7z", string sha = Sha) => $$$"""
        {"url":"{{{url}}}","file":"{{{file}}}","sha256":"{{{sha}}}",
         "vulkanLoader":{"url":"https://e.test/v.zip","file":"v.zip","sha256":"{{{Sha}}}","entry":"v/x64/vulkan-1.dll"}}
        """;
}
