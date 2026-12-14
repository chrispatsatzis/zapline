using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using Zapline.Core.Engine;

namespace Zapline.Core.Tests.Fixtures;

/// <summary>
/// A fake engine feed: a real 7-Zip (LZMA2) archive made with 7-Zip 24 on Windows (include/mpv/client.h and libmpv-2.dll, both
/// small text files), a zip built in memory with the Vulkan loader's layout, and a lock whose pins match both. Never the network.
/// </summary>
internal sealed class EngineFixture
{
    public const string SevenZipBase64 =
        "N3q8ryccAASEMfjBwwAAAAAAAAAiAAAAAAAAAMRl0jYBADwvKiBmYWtlIGhlYWRlciAqLwpmYWtlIGxpYm1wdi0yLmRsbCBmb3IgWmFwbGluZSBlbmdpbmUgdGVzdHMKAAAAgTMHrg/R/+M9QMCQ0v99aU2C5Zs+KeU+nXRotZtai9yufVp9KB6IzHMv3v3176DZJ8nIbIfybm5KW5YFc9noeKG1GFoUhU2EDERNZvXnQ/1fzn5SkwqY0rp99XbF4DfCnEUznVi3ic03gR2ct7zM0ywsM90u/1hE/RTgnX3FnAAXBkEBCYCCAAcLAQABIwMBAQVdABAAAAyA1goBpuiejAAA";

    public const string LibmpvText = "fake libmpv-2.dll for Zapline engine tests\n";
    public const string VulkanText = "fake vulkan-1.dll for Zapline engine tests\n";
    public const string VulkanEntry = "VulkanRT-X64-0.0.0.0-Components/x64/vulkan-1.dll";
    public const string LibmpvUrl = "https://engine.test/mpv-dev.7z";
    public const string VulkanUrl = "https://engine.test/VulkanRT.zip";

    public byte[] SevenZip { get; } = Convert.FromBase64String(SevenZipBase64);
    public byte[] Zip { get; } = BuildZip(VulkanEntry, VulkanText);
    public EngineLock Lock { get; }

    public EngineFixture()
    {
        Lock = new EngineLock(
            new EnginePin("libmpv", LibmpvUrl, "mpv-dev.7z", Sha(SevenZip), "libmpv-2.dll", "libmpv-2.dll", "libmpv.sha256",
                Sha(Encoding.UTF8.GetBytes(LibmpvText)), EngineArchive.SevenZip),
            new EnginePin("the Vulkan loader", VulkanUrl, "VulkanRT.zip", Sha(Zip), VulkanEntry, "vulkan-1.dll", "vulkan-1.sha256",
                Sha(Encoding.UTF8.GetBytes(VulkanText)), EngineArchive.Zip));
    }

    /// <summary>Serves both archives; anything else is a 404.</summary>
    public FakeHttpHandler Handler() => new(r => r.RequestUri!.AbsoluteUri switch
    {
        LibmpvUrl => FakeHttpHandler.Bytes(SevenZip),
        VulkanUrl => FakeHttpHandler.Bytes(Zip),
        _ => FakeHttpHandler.Status(HttpStatusCode.NotFound),
    });

    public static string Sha(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    public static byte[] BuildZip(string entry, string text) => BuildZip((entry, text));

    public static byte[] BuildZip(params (string Entry, string Text)[] entries)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (entry, text) in entries)
            {
                using var writer = new StreamWriter(zip.CreateEntry(entry).Open());
                writer.Write(text);
            }
        }

        return buffer.ToArray();
    }

    /// <summary>macOS's pin: a zip of dylibs installed whole (built like .github/workflows/macos-libmpv.yml's, from small texts).</summary>
    public static EnginePin MacPin(byte[] zip) => new("libmpv", MacUrl, "libmpv-macos-arm64.zip", Sha(zip), "libmpv.2.dylib",
        "libmpv.2.dylib", "libmpv.sha256", null, EngineArchive.Zip, WholeArchive: true);

    public const string MacUrl = "https://engine.test/libmpv-macos-arm64.zip";
}
