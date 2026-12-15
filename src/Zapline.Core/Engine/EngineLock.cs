using System.Text.Json;

namespace Zapline.Core.Engine;

/// <summary>How a pinned archive is packed.</summary>
public enum EngineArchive
{
    SevenZip,
    Zip,
}

/// <summary>
/// One pinned engine download (spec §9): the upstream archive (URL, file name, SHA-256), the entry inside it, the DLL it
/// becomes, the stamp file that marks it installed (it holds the archive's SHA-256, as scripts/fetch-libmpv.ps1 writes it), and
/// the DLL's own SHA-256 when the lock has one. A <paramref name="WholeArchive"/> pin (macOS: libmpv and the dylibs it links)
/// installs every file of the archive; <paramref name="Entry"/> is then the one that must be among them.
/// </summary>
public sealed record EnginePin(string Name, string Url, string File, string Sha256, string Entry, string DllName, string StampName,
    string? DllSha256, EngineArchive Archive, bool WholeArchive = false);

/// <summary>
/// lib/libmpv.lock.json: libmpv at the top level, the Vulkan loader under <c>vulkanLoader</c> (Windows), and the zip of libmpv
/// for Apple silicon under <c>macosArm64</c>, built by .github/workflows/macos-libmpv.yml (absent until one is published).
/// </summary>
public sealed record EngineLock(EnginePin Libmpv, EnginePin VulkanLoader, EnginePin? MacArm64 = null)
{
    /// <summary>Windows' pins, in install order.</summary>
    public IReadOnlyList<EnginePin> Pins => [Libmpv, VulkanLoader];

    /// <exception cref="FormatException">A field is missing or malformed, or a URL is neither https nor loopback http.</exception>
    public static EngineLock Parse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            return new EngineLock(
                Pin(root, "libmpv", EngineLocation.LibmpvFile, "libmpv.sha256", defaultEntry: EngineLocation.LibmpvFile),
                Pin(root.GetProperty("vulkanLoader"), "the Vulkan loader", EngineLocation.VulkanFile, "vulkan-1.sha256", defaultEntry: null),
                root.TryGetProperty("macosArm64", out var mac) ? MacPin(mac) : null);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new FormatException("The playback engine lock file is malformed.", ex);
        }
    }

    private static EnginePin Pin(JsonElement e, string name, string dll, string stamp, string? defaultEntry)
    {
        var url = Text(e, "url") ?? throw Missing("url");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !(uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
        {
            throw new FormatException($"Engine downloads must use https (or loopback http in tests): {name}.");
        }

        var file = Text(e, "file") ?? throw Missing("file");
        var archive = file.EndsWith(".7z", StringComparison.OrdinalIgnoreCase) ? EngineArchive.SevenZip
            : file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ? EngineArchive.Zip
            : throw new FormatException($"Unknown engine archive type: {file}.");
        return new EnginePin(name, url, file, Hash(e, "sha256") ?? throw Missing("sha256"),
            Text(e, "entry") ?? defaultEntry ?? throw Missing("entry"), dll, stamp, Hash(e, "dllSha256"), archive);
    }

    private static EnginePin MacPin(JsonElement e)
    {
        var pin = Pin(e, "libmpv", EngineLocation.MacLibmpvFile, "libmpv.sha256", defaultEntry: EngineLocation.MacLibmpvFile);
        if (pin.Archive != EngineArchive.Zip)
        {
            throw new FormatException("macOS's libmpv must be a zip.");
        }

        // The installed file is always libmpv.2.dylib: another entry would install and then never read as installed.
        return pin.Entry == EngineLocation.MacLibmpvFile
            ? pin with { WholeArchive = true }
            : throw new FormatException("macOS's libmpv entry must be " + EngineLocation.MacLibmpvFile + ".");
    }

    private static string? Text(JsonElement e, string property) =>
        e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;

    private static string? Hash(JsonElement e, string property)
    {
        if (Text(e, property) is not { } value)
        {
            return null;
        }

        if (value.Length != 64 || !value.All(Uri.IsHexDigit))
        {
            throw new FormatException($"\"{property}\" must be 64 hex digits.");
        }

        return value.ToLowerInvariant();
    }

    private static FormatException Missing(string property) => new($"The playback engine lock lacks \"{property}\".");
}
