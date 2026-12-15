using System.Net;
using System.Text;
using Microsoft.Extensions.Time.Testing;
using Zapline.Core.Engine;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

public sealed class EngineInstallerTests
{
    private readonly EngineFixture _feed = new();

    private static EngineLocation Location(TempDir dir) => new(Path.Combine(dir.Path, "engine"), IsPackaged: true);

    private static EngineInstaller Installer(HttpMessageHandler handler, TimeProvider? time = null) =>
        new(new HttpClient(handler), time ?? TimeProvider.System);

    private static void AssertClean(string engine)
    {
        Assert.Empty(Directory.GetDirectories(engine, ".staging-*"));
        Assert.Empty(Directory.GetFiles(engine, "*.tmp"));
    }

    [Fact]
    public async Task FreshFolder_InstallsBothDllsAndStamps()
    {
        using var dir = new TempDir();
        var location = Location(dir);
        var handler = _feed.Handler();

        await Installer(handler).InstallAsync(location.Directory, _feed.Lock, progress: null, CancellationToken.None);

        Assert.True(EngineState.IsInstalled(location.Directory, _feed.Lock));
        Assert.Equal(EngineFixture.LibmpvText, File.ReadAllText(Path.Combine(location.Directory, "libmpv-2.dll")));
        Assert.Equal(EngineFixture.VulkanText, File.ReadAllText(Path.Combine(location.Directory, "vulkan-1.dll")));
        Assert.Equal(_feed.Lock.Libmpv.Sha256, File.ReadAllText(Path.Combine(location.Directory, "libmpv.sha256")).Trim());
        Assert.Equal(2, handler.Requests.Count);
        AssertClean(location.Directory);
    }

    [Fact]
    public async Task InstalledPins_AreSkipped_AndStaleOnesReplaced()
    {
        using var dir = new TempDir();
        var engine = Location(dir).Directory;
        await Installer(_feed.Handler()).InstallAsync(engine, _feed.Lock, null, CancellationToken.None);

        var again = _feed.Handler();
        await Installer(again).InstallAsync(engine, _feed.Lock, null, CancellationToken.None);
        Assert.Empty(again.Requests);

        File.WriteAllText(Path.Combine(engine, "vulkan-1.dll"), "old");
        File.WriteAllText(Path.Combine(engine, "vulkan-1.sha256"), new string('0', 64)); // a lock that pinned another loader
        var onlyVulkan = _feed.Handler();
        await Installer(onlyVulkan).InstallAsync(engine, _feed.Lock, null, CancellationToken.None);

        Assert.Equal([EngineFixture.VulkanUrl], onlyVulkan.Requests.Select(r => r.RequestUri!.AbsoluteUri));
        Assert.Equal(EngineFixture.VulkanText, File.ReadAllText(Path.Combine(engine, "vulkan-1.dll")));
    }

    public static TheoryData<string, EngineFailure> Failures => new()
    {
        { "archive-sha", EngineFailure.Checksum },
        { "dll-sha", EngineFailure.Checksum },
        { "404", EngineFailure.HttpStatus },
        { "network", EngineFailure.Network },
        { "no-entry", EngineFailure.Archive },
        { "corrupt", EngineFailure.Archive },
    };

    [Theory]
    [MemberData(nameof(Failures))]
    public async Task Failure_LeavesTheLibmpvPinUninstalled(string kind, EngineFailure expected)
    {
        using var dir = new TempDir();
        var engine = Location(dir).Directory;
        var pins = kind switch
        {
            "archive-sha" => _feed.Lock with { Libmpv = _feed.Lock.Libmpv with { Sha256 = new string('a', 64) } },
            "dll-sha" => _feed.Lock with { Libmpv = _feed.Lock.Libmpv with { DllSha256 = new string('b', 64) } },
            "no-entry" => _feed.Lock with { Libmpv = _feed.Lock.Libmpv with { Entry = "bin/libmpv-2.dll" } },
            "corrupt" => _feed.Lock with { Libmpv = _feed.Lock.Libmpv with { Sha256 = EngineFixture.Sha(Encoding.UTF8.GetBytes("not a 7z")) } },
            _ => _feed.Lock,
        };
        var handler = new FakeHttpHandler(r => kind switch
        {
            "404" => FakeHttpHandler.Status(HttpStatusCode.NotFound),
            "network" => throw new HttpRequestException("connection refused"),
            "corrupt" => FakeHttpHandler.Text("not a 7z"),
            _ => FakeHttpHandler.Bytes(_feed.SevenZip),
        });

        var ex = await Assert.ThrowsAsync<EngineInstallException>(
            () => Installer(handler).InstallAsync(engine, pins, null, CancellationToken.None));

        Assert.Equal(expected, ex.Failure);
        Assert.DoesNotContain("://", ex.Message, StringComparison.Ordinal); // no URL in the message; "HTTP 404" is expected
        Assert.False(File.Exists(Path.Combine(engine, "libmpv-2.dll")));
        Assert.False(File.Exists(Path.Combine(engine, "libmpv.sha256")));
        AssertClean(engine);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoBytesFor30Seconds_IsStalled(bool wrapCancellation)
    {
        using var dir = new TempDir();
        var time = new FakeTimeProvider();
        var body = new HangingStream(wrapCancellation);
        var handler = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) });

        var install = Installer(handler, time).InstallAsync(Location(dir).Directory, _feed.Lock, null, CancellationToken.None);
        await body.Reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
        time.Advance(EngineInstaller.StallTimeout + TimeSpan.FromSeconds(1));

        var ex = await Assert.ThrowsAsync<EngineInstallException>(() => install.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(EngineFailure.Stalled, ex.Failure);
        AssertClean(Location(dir).Directory);
    }

    [Fact]
    public async Task SlowButSteadyDownload_IsNotStalled()
    {
        using var dir = new TempDir();
        var engine = Location(dir).Directory;
        var time = new FakeTimeProvider();
        var handler = new FakeHttpHandler(r => r.RequestUri!.AbsoluteUri == EngineFixture.LibmpvUrl
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SlowStream(_feed.SevenZip, time)) }
            : FakeHttpHandler.Bytes(_feed.Zip));

        await Installer(handler, time).InstallAsync(engine, _feed.Lock, null, CancellationToken.None)
            .WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(EngineState.IsInstalled(engine, _feed.Lock));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancel_ThenRetry_Installs(bool wrapCancellation)
    {
        using var dir = new TempDir();
        var engine = Location(dir).Directory;
        var body = new HangingStream(wrapCancellation);
        using var cts = new CancellationTokenSource();
        var hanging = new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(body) });

        var install = Installer(hanging).InstallAsync(engine, _feed.Lock, null, cts.Token);
        await body.Reading.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => install.WaitAsync(TimeSpan.FromSeconds(10)));
        AssertClean(engine);

        await Installer(_feed.Handler()).InstallAsync(engine, _feed.Lock, null, CancellationToken.None);
        Assert.True(EngineState.IsInstalled(engine, _feed.Lock));
    }

    [Fact]
    public async Task CrashLeftovers_AreRemoved()
    {
        using var dir = new TempDir();
        var engine = Directory.CreateDirectory(Location(dir).Directory).FullName;
        Directory.CreateDirectory(Path.Combine(engine, ".staging-0123", "x"));
        File.WriteAllText(Path.Combine(engine, "libmpv.sha256.tmp"), "half");

        await Installer(_feed.Handler()).InstallAsync(engine, _feed.Lock, null, CancellationToken.None);

        AssertClean(engine);
    }

    [Fact]
    public async Task Progress_FollowsTheStages()
    {
        using var dir = new TempDir();
        var seen = new List<EngineProgress>();

        await Installer(_feed.Handler()).InstallAsync(Location(dir).Directory, _feed.Lock, new SyncProgress(seen.Add), CancellationToken.None);

        var libmpv = seen.Where(p => p.Pin == _feed.Lock.Libmpv).ToList();
        Assert.Equal(_feed.SevenZip.Length, libmpv.Last(p => p.Stage == EngineStage.Downloading).BytesTotal);
        Assert.Equal(_feed.SevenZip.Length, libmpv.Last(p => p.Stage == EngineStage.Downloading).BytesDone);
        Assert.Equal(
            [EngineStage.Downloading, EngineStage.Verifying, EngineStage.Extracting, EngineStage.Installing],
            libmpv.Select(p => p.Stage).Distinct());
        Assert.True(seen.FindLastIndex(p => p.Pin == _feed.Lock.Libmpv) < seen.FindIndex(p => p.Pin == _feed.Lock.VulkanLoader));
    }

    /// <summary>Reports synchronously (Progress&lt;T&gt; would post to the thread pool and race the assertions).</summary>
    private sealed class SyncProgress(Action<EngineProgress> report) : IProgress<EngineProgress>
    {
        public void Report(EngineProgress value) => report(value);
    }

    /// <summary>A response body that never yields a byte until its read is cancelled.</summary>
    private sealed class HangingStream(bool wrapCancellation) : Stream
    {
        public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            Reading.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException ex) when (wrapCancellation)
            {
                throw new IOException("The response body stopped reading.", ex);
            }

            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    // Each read makes progress within the stall timeout, but the complete download takes longer.
    private sealed class SlowStream(byte[] data, FakeTimeProvider time) : MemoryStream(data, writable: false)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            time.Advance(TimeSpan.FromSeconds(20));
            return base.ReadAsync(buffer[..Math.Min(buffer.Length, 64)], ct);
        }
    }

    [Fact]
    public async Task WholeArchive_InstallsEveryDylib_AndReplacesTheOldSet()
    {
        using var dir = new TempDir();
        var engine = Location(dir).Directory;
        Directory.CreateDirectory(engine);
        File.WriteAllText(Path.Combine(engine, "libavcodec.61.dylib"), "an older build's library");
        File.WriteAllText(Path.Combine(engine, "libmpv.sha256"), new string('0', 64));
        var zip = EngineFixture.BuildZip(("libmpv.2.dylib", "mpv"), ("libavcodec.62.dylib", "avcodec"));
        var pin = EngineFixture.MacPin(zip);

        await Installer(new FakeHttpHandler(_ => FakeHttpHandler.Bytes(zip))).InstallAsync(engine, [pin], null, CancellationToken.None);

        Assert.True(EngineState.IsInstalled(engine, pin));
        Assert.Equal(["libavcodec.62.dylib", "libmpv.2.dylib", "libmpv.sha256"],
            Directory.GetFiles(engine).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal("avcodec", File.ReadAllText(Path.Combine(engine, "libavcodec.62.dylib")));
        AssertClean(engine);
    }

    [Theory]
    [InlineData("._libmpv.2.dylib")]   // an AppleDouble entry from ditto's resource forks
    [InlineData("lib/libavcodec.62.dylib")]
    [InlineData("README.txt")]
    [InlineData("LIBMPV.2.dylib")]     // collides with libmpv.2.dylib on macOS's case-insensitive file system
    [InlineData(null)]                 // no libmpv.2.dylib
    public async Task WholeArchive_RefusesAnythingButDylibsAtTheTop(string? extra)
    {
        using var dir = new TempDir();
        var engine = Location(dir).Directory;
        var zip = extra is null
            ? EngineFixture.BuildZip(("libavcodec.62.dylib", "avcodec"))
            : EngineFixture.BuildZip(("libmpv.2.dylib", "mpv"), (extra, "x"));
        var pin = EngineFixture.MacPin(zip);

        var ex = await Assert.ThrowsAsync<EngineInstallException>(() =>
            Installer(new FakeHttpHandler(_ => FakeHttpHandler.Bytes(zip))).InstallAsync(engine, [pin], null, CancellationToken.None));

        Assert.Equal(EngineFailure.Archive, ex.Failure);
        Assert.Empty(Directory.GetFiles(engine));
        AssertClean(engine);
    }
}
