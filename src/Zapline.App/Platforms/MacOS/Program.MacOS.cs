using Avalonia;

namespace Zapline.App;

internal static partial class Program
{
    /// <summary>
    /// macOS: mpv's render API draws with OpenGL into MpvVideoView's framebuffer, so the compositor must be Avalonia's native
    /// OpenGL (CGL) backend; Metal has no GL context to share, and VideoToolbox frames reach GL as IOSurface textures. It is
    /// 12.2.1's default; pinned like ANGLE on Windows, so a new default can't quietly turn the video off.
    /// </summary>
    internal static AvaloniaNativePlatformOptions MacOptions() =>
        new() { RenderingMode = new[] { AvaloniaNativeRenderingMode.OpenGl } };
}
