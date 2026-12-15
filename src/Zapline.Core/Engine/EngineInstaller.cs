using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using SharpCompress.Archives.SevenZip;
using SharpCompress.Common;

namespace Zapline.Core.Engine;

public enum EngineStage
{
    Downloading,
    Verifying,
    Extracting,
    Installing,
}

/// <summary>One step of an install. <see cref="BytesTotal"/> is the server's Content-Length, when it sent one.</summary>
public sealed record EngineProgress(EnginePin Pin, EngineStage Stage, long BytesDone, long? BytesTotal);

public enum EngineFailure
{
    Network,
    HttpStatus,
    Stalled,
    Checksum,
    Archive,
    Disk,
}

/// <summary>A failed install. The message is fixed, user-facing text (never a URL); the inner exception has the details for the log.</summary>
public sealed class EngineInstallException(EngineFailure failure, string message, Exception? inner = null) : Exception(message, inner)
{
    public EngineFailure Failure { get; } = failure;
}

/// <summary>
/// Installs the pinned playback engine into an engine folder (spec §9). For each pin that isn't installed: download into a
/// staging folder inside the engine folder (hashing while it streams), check the archive's SHA-256, extract the one entry, check
/// the DLL's SHA-256, move the DLL into place, write the stamp last. A whole-archive pin (macOS) extracts every dylib instead and
/// replaces the folder's dylibs with them. A failure or cancel leaves that pin uninstalled and is simply retried by calling again.
/// Runs on the thread pool; nothing here touches the UI.
/// </summary>
public sealed class EngineInstaller(HttpClient http, TimeProvider time)
{
    /// <summary>A download that receives nothing for this long fails as <see cref="EngineFailure.Stalled"/>.</summary>
    public static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

    private const long ReportEvery = 256 * 1024;
    private const string StagingPrefix = ".staging-";

    public Task InstallAsync(string engineDirectory, EngineLock pins, IProgress<EngineProgress>? progress, CancellationToken ct) =>
        InstallAsync(engineDirectory, pins.Pins, progress, ct);

    public async Task InstallAsync(string engineDirectory, IReadOnlyList<EnginePin> pins, IProgress<EngineProgress>? progress,
        CancellationToken ct)
    {
        string staging;
        try
        {
            Directory.CreateDirectory(engineDirectory);
            RemoveLeftovers(engineDirectory);
            staging = Directory.CreateDirectory(Path.Combine(engineDirectory, StagingPrefix + Guid.NewGuid().ToString("N"))).FullName;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw Disk(ex);
        }

        try
        {
            foreach (var pin in pins)
            {
                if (EngineState.IsInstalled(engineDirectory, pin))
                {
                    continue;
                }

                var archive = Path.Combine(staging, pin.File);
                await DownloadAsync(pin, archive, progress, ct).ConfigureAwait(false);

                progress?.Report(new EngineProgress(pin, EngineStage.Extracting, 0, null));
                var files = Path.Combine(staging, "files");
                var dll = pin.WholeArchive ? Path.Combine(files, pin.Entry) : Path.Combine(staging, pin.DllName);
                await Task.Run(() =>
                {
                    if (pin.WholeArchive)
                    {
                        ExtractAll(pin, archive, files, ct);
                    }
                    else
                    {
                        ExtractEntry(pin, archive, dll, ct);
                    }
                }, ct).ConfigureAwait(false);
                if (pin.DllSha256 is { } expected && !string.Equals(await HashFileAsync(dll, ct).ConfigureAwait(false), expected, StringComparison.Ordinal))
                {
                    throw Checksum();
                }

                progress?.Report(new EngineProgress(pin, EngineStage.Installing, 0, null));
                if (pin.WholeArchive)
                {
                    InstallAll(engineDirectory, files, pin);
                }
                else
                {
                    Install(engineDirectory, dll, pin);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && !ct.IsCancellationRequested)
        {
            throw Disk(ex);
        }
        finally
        {
            TryDelete(staging);
        }
    }

    /// <summary>Extracts <see cref="EnginePin.Entry"/> from the verified archive to <paramref name="target"/>.</summary>
    internal static void ExtractEntry(EnginePin pin, string archivePath, string target, CancellationToken ct)
    {
        try
        {
            var source = pin.Archive == EngineArchive.SevenZip
                ? OpenSevenZipEntry(archivePath, pin.Entry, out var owner)
                : OpenZipEntry(archivePath, pin.Entry, out owner);
            using (owner)
            using (source)
            using (var output = File.Create(target))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    output.Write(buffer, 0, read);
                }
            }
        }
        catch (Exception ex) when (ex is SharpCompressException or InvalidDataException or KeyNotFoundException
            or NotSupportedException or IndexOutOfRangeException or ArgumentException)
        {
            throw new EngineInstallException(EngineFailure.Archive, "A downloaded archive couldn't be read, so Zapline didn't use it. Try again.", ex);
        }
    }

    /// <summary>
    /// Extracts every entry of a verified whole-archive zip into <paramref name="target"/>. Each must be a dylib at the top of the
    /// archive (macos-libmpv.yml packs nothing else), and <see cref="EnginePin.Entry"/> must be among them.
    /// </summary>
    internal static void ExtractAll(EnginePin pin, string archivePath, string target, CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(target);
            using var zip = ZipFile.OpenRead(archivePath);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // macOS's file system ignores case by default
            foreach (var entry in zip.Entries)
            {
                ct.ThrowIfCancellationRequested();
                if (entry.FullName != entry.Name || entry.Name.StartsWith('.') || !entry.Name.EndsWith(".dylib", StringComparison.Ordinal)
                    || !names.Add(entry.Name))
                {
                    throw new InvalidDataException("Unexpected entry in the engine archive: " + entry.FullName);
                }

                entry.ExtractToFile(Path.Combine(target, entry.Name));
            }

            if (!File.Exists(Path.Combine(target, pin.Entry)))
            {
                throw new KeyNotFoundException(pin.Entry);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or KeyNotFoundException or NotSupportedException or ArgumentException)
        {
            throw new EngineInstallException(EngineFailure.Archive, "A downloaded archive couldn't be read, so Zapline didn't use it. Try again.", ex);
        }
    }

    private static Stream OpenSevenZipEntry(string path, string entry, out IDisposable owner)
    {
        // Deviation 3: the pinned archive needs a 64 MiB + 1 LZMA2 dictionary, one byte over SharpCompress's default limit.
        // The archive's SHA-256 has already matched the lock, so it is trusted input.
        DictionarySizeLimits.Lzma2 = Math.Max(DictionarySizeLimits.Lzma2, 128L << 20);
        var archive = SevenZipArchive.OpenArchive(path);
        owner = archive;
        try
        {
            var match = archive.Entries.FirstOrDefault(e => !e.IsDirectory && SameEntry(e.Key, entry))
                ?? throw new KeyNotFoundException(entry);
            return match.OpenEntryStream();
        }
        catch
        {
            archive.Dispose();
            throw;
        }
    }

    private static Stream OpenZipEntry(string path, string entry, out IDisposable owner)
    {
        var zip = ZipFile.OpenRead(path);
        owner = zip;
        try
        {
            var match = zip.Entries.FirstOrDefault(e => SameEntry(e.FullName, entry))
                ?? throw new KeyNotFoundException(entry);
            return match.Open();
        }
        catch
        {
            zip.Dispose();
            throw;
        }
    }

    private static bool SameEntry(string? key, string entry) =>
        key is not null && string.Equals(key.Replace('\\', '/').TrimStart('/'), entry.Replace('\\', '/').TrimStart('/'), StringComparison.OrdinalIgnoreCase);

    private async Task DownloadAsync(EnginePin pin, string target, IProgress<EngineProgress>? progress, CancellationToken ct)
    {
        using var stall = new CancellationTokenSource(StallTimeout, time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stall.Token);
        try
        {
            using var response = await http.GetAsync(pin.Url, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new EngineInstallException(EngineFailure.HttpStatus,
                    $"The download server answered with an error (HTTP {(int)response.StatusCode}). Try again later.");
            }

            var total = response.Content.Headers.ContentLength;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var body = await response.Content.ReadAsStreamAsync(linked.Token).ConfigureAwait(false))
            await using (var file = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                long done = 0, reported = 0;
                progress?.Report(new EngineProgress(pin, EngineStage.Downloading, 0, total));
                while (true)
                {
                    stall.CancelAfter(StallTimeout);
                    int read;
                    try
                    {
                        read = await body.ReadAsync(buffer, linked.Token).ConfigureAwait(false);
                    }
                    catch (IOException ex)
                    {
                        if (linked.IsCancellationRequested)
                        {
                            throw new OperationCanceledException(ex.Message, ex, linked.Token);
                        }

                        // Keep response-body failures distinct from failures writing the staging file.
                        throw new HttpRequestException(ex.Message, ex);
                    }

                    if (read == 0)
                    {
                        break;
                    }

                    hash.AppendData(buffer, 0, read);
                    await file.WriteAsync(buffer.AsMemory(0, read), linked.Token).ConfigureAwait(false);
                    done += read;
                    if (done - reported >= ReportEvery)
                    {
                        reported = done;
                        progress?.Report(new EngineProgress(pin, EngineStage.Downloading, done, total));
                    }
                }

                progress?.Report(new EngineProgress(pin, EngineStage.Downloading, done, total));
            }

            progress?.Report(new EngineProgress(pin, EngineStage.Verifying, 0, null));
            if (!string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), pin.Sha256, StringComparison.Ordinal))
            {
                throw Checksum();
            }
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && stall.IsCancellationRequested)
        {
            throw new EngineInstallException(EngineFailure.Stalled, "The download stopped responding. Check your connection and try again.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new EngineInstallException(EngineFailure.Network,
                "Zapline couldn't reach the download server. Check your internet connection and try again.", ex);
        }
    }

    private static void Install(string engineDirectory, string stagedDll, EnginePin pin)
    {
        var stamp = Path.Combine(engineDirectory, pin.StampName);
        File.Delete(stamp); // from here until the last line the pin reads as "not installed"
        File.Move(stagedDll, Path.Combine(engineDirectory, pin.DllName), overwrite: true);
        WriteStamp(stamp, pin);
    }

    /// <summary>
    /// A whole-archive pin replaces every dylib in the engine folder (a newer build may name its libraries differently), so the
    /// folder must be its own: macOS's <c>{dataRoot}/engine</c>.
    /// </summary>
    private static void InstallAll(string engineDirectory, string stagedFiles, EnginePin pin)
    {
        var stamp = Path.Combine(engineDirectory, pin.StampName);
        File.Delete(stamp); // from here until the last line the pin reads as "not installed"
        foreach (var old in Directory.EnumerateFiles(engineDirectory, "*.dylib"))
        {
            File.Delete(old);
        }

        foreach (var file in Directory.EnumerateFiles(stagedFiles))
        {
            File.Move(file, Path.Combine(engineDirectory, Path.GetFileName(file)));
        }

        WriteStamp(stamp, pin);
    }

    private static void WriteStamp(string stamp, EnginePin pin)
    {
        var temporary = stamp + ".tmp";
        File.WriteAllText(temporary, pin.Sha256);
        File.Move(temporary, stamp, overwrite: true);
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct).ConfigureAwait(false));
    }

    private static void RemoveLeftovers(string engineDirectory)
    {
        foreach (var dir in Directory.EnumerateDirectories(engineDirectory, StagingPrefix + "*"))
        {
            TryDelete(dir);
        }

        foreach (var file in Directory.EnumerateFiles(engineDirectory, "*.tmp"))
        {
            File.Delete(file);
        }
    }

    private static void TryDelete(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The next run removes it.
        }
    }

    private static EngineInstallException Checksum() => new(EngineFailure.Checksum,
        "A downloaded file didn't match its pinned checksum, so Zapline didn't use it. Try again; if it keeps happening, please report it.");

    private static EngineInstallException Disk(Exception inner) => new(EngineFailure.Disk,
        "Zapline couldn't write its playback engine folder. Check that the disk has about 200 MB free and try again.", inner);
}
