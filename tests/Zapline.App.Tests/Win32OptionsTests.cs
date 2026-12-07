using Avalonia;
using Xunit;

namespace Zapline.App.Tests;

public class Win32OptionsTests
{
    [Fact]
    public void Default_UsesDirectCompositionFirst_AndAngleEgl()
    {
        var o = Program.Win32Options(null);
        Assert.Equal(Win32CompositionMode.DirectComposition, o.CompositionMode![0]);
        Assert.Equal([Win32RenderingMode.AngleEgl], o.RenderingMode);
    }

    [Fact]
    public void WglSpikeOption_KeepsWgl()
    {
        Assert.Equal([Win32RenderingMode.Wgl], Program.Win32Options("wgl").RenderingMode);
    }
}
