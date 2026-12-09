using Avalonia.OpenGL;

namespace Zapline.App.Tests;

public sealed class StartupErrorsTests
{
    // Avalonia.Win32 12.2.1's text when no Win32RenderingMode in the list could start (here: AngleEgl only).
    private const string NoRenderingMode = "Win32PlatformOptions.RenderingMode has a value of \"AngleEgl\", but no options were applied.";

    [Fact]
    public void AvaloniasNoRenderingModeError_IsAVideoStartFailure()
    {
        Assert.True(StartupErrors.IsVideoStartFailure(new InvalidOperationException(NoRenderingMode)));
        Assert.True(StartupErrors.IsVideoStartFailure(new System.Reflection.TargetInvocationException(new InvalidOperationException(NoRenderingMode))));
        Assert.True(StartupErrors.IsVideoStartFailure(new AggregateException(new OpenGlException("eglInitialize failed"))));
    }

    [Fact]
    public void OtherErrors_AreNot()
    {
        Assert.False(StartupErrors.IsVideoStartFailure(new InvalidOperationException("Sequence contains no elements")));
        Assert.False(StartupErrors.IsVideoStartFailure(new DllNotFoundException("libmpv-2.dll")));
        Assert.False(StartupErrors.IsVideoStartFailure(new IOException("disk full")));
    }

    [Fact]
    public void TheMessage_NamesTheCauses_AndAsksAboutTheLogs()
    {
        Assert.Equal("Zapline can't show video", StartupErrors.Title);
        foreach (var part in new[] { "Direct3D 11", "graphics driver", "Remote Desktop", "virtual machine", "Open the logs folder now?" })
        {
            Assert.Contains(part, StartupErrors.Text, StringComparison.Ordinal);
        }
    }
}
