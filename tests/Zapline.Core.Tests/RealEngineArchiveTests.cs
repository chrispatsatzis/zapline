using Zapline.Core.Engine;
using Zapline.Core.Tests.Fixtures;

namespace Zapline.Core.Tests;

/// <summary>
/// The real pinned libmpv archive (solid, BCJ2 + LZMA2 with a 64 MiB + 1 dictionary) through the same extraction code. Opt-in and
/// offline: ZAPLINE_REAL_ENGINE_ARCHIVE names a local copy (e.g. one downloaded by scripts/fetch-libmpv.ps1). About 6 s.
/// </summary>
public sealed class RealEngineArchiveTests
{
    [Fact]
    public void PinnedArchive_ExtractsThePinnedDll()
    {
        var archive = Environment.GetEnvironmentVariable("ZAPLINE_REAL_ENGINE_ARCHIVE");
        Assert.SkipWhen(string.IsNullOrEmpty(archive), "ZAPLINE_REAL_ENGINE_ARCHIVE is not set");
        var pin = EngineLock.Parse(File.ReadAllText(RepoFiles.Path("lib/libmpv.lock.json"))).Libmpv;
        using var dir = new TempDir();
        var dll = dir.File("libmpv-2.dll");

        EngineInstaller.ExtractEntry(pin, archive!, dll, CancellationToken.None);

        Assert.Equal(pin.DllSha256, EngineFixture.Sha(File.ReadAllBytes(dll)));
    }
}
