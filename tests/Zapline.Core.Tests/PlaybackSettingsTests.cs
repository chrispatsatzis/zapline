using Zapline.Core;
using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class PlaybackSettingsTests
{
    [Fact]
    public void Overrides_FollowTheSettings()
    {
        Assert.Equal("auto-safe", PlaybackSettings.Default.MpvOverrides()["hwdec"]);
        Assert.Equal("64MiB", PlaybackSettings.Default.MpvOverrides()["demuxer-max-bytes"]);
        var off = new PlaybackSettings(HardwareDecoding: false, BufferMegabytes: 4000);
        Assert.Equal("no", off.MpvOverrides()["hwdec"]);
        Assert.Equal("512MiB", off.MpvOverrides()["demuxer-max-bytes"]);
    }

    [Fact]
    public void Overrides_CarryDeinterlace_AndTheShaderCacheDirWhenGiven()
    {
        Assert.Equal("auto", PlaybackSettings.Default.MpvOverrides()["deinterlace"]);
        Assert.Equal("no", new PlaybackSettings(Deinterlace: false).MpvOverrides()["deinterlace"]);
        Assert.DoesNotContain("gpu-shader-cache-dir", PlaybackSettings.Default.MpvOverrides().Keys);
        var paths = new AppPaths("/data", IsPortable: false);
        Assert.Equal(paths.ShaderCache, PlaybackSettings.Default.MpvOverrides(paths.ShaderCache)["gpu-shader-cache-dir"]);
    }

    [Fact]
    public void Store_RoundTripsTheDeinterlaceChoice()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        paths.EnsureCreated();
        var store = ProfileStore.Load(paths, new FakeProtector());
        store.SetPlayback(new PlaybackSettings(Deinterlace: false));

        Assert.False(ProfileStore.Load(paths, new FakeProtector()).Playback.Deinterlace);
        Assert.False(ProfileStore.ReadPlaybackSettings(paths).Deinterlace);
    }

    [Fact]
    public void Store_RoundTripsTheEvenFilmTimingChoice_AndAnOldFileMeansAutomatic()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        paths.EnsureCreated();
        Assert.True(PlaybackSettings.Default.EvenFilmTiming);
        Assert.True(new StoredPlayback().ToSettings().EvenFilmTiming); // a file without the key
        var store = ProfileStore.Load(paths, new FakeProtector());
        store.SetPlayback(new PlaybackSettings(EvenFilmTiming: false));

        Assert.False(ProfileStore.Load(paths, new FakeProtector()).Playback.EvenFilmTiming);
        Assert.False(ProfileStore.ReadPlaybackSettings(paths).EvenFilmTiming);
    }

    [Fact]
    public void Store_RoundTripsThePlaybackObject_AndTheStaticReaderSeesIt()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        paths.EnsureCreated();
        var store = ProfileStore.Load(paths, new FakeProtector());
        var settings = new PlaybackSettings(false, 128, "MyUA/1", LiveFormatDefault.M3u8);
        store.SetPlayback(settings);

        Assert.Equal(settings, ProfileStore.Load(paths, new FakeProtector()).Playback);
        Assert.Equal(settings, ProfileStore.ReadPlaybackSettings(paths));
    }

    [Fact]
    public void Reader_ReturnsDefaults_ForMissingOrBrokenFiles()
    {
        using var dir = new TempDir();
        var paths = new AppPaths(dir.Path, false);
        Assert.Equal(PlaybackSettings.Default, ProfileStore.ReadPlaybackSettings(paths));
        paths.EnsureCreated();
        File.WriteAllText(paths.SettingsFile, "{ not json");
        Assert.Equal(PlaybackSettings.Default, ProfileStore.ReadPlaybackSettings(paths));
    }
}
