using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Threading;
using Zapline.App.Controls;
using Zapline.App.Services;

namespace Zapline.App.Tests;

public sealed class ChannelLogoTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "zapline-logo-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        LogoCache.Shared = null;
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    [AvaloniaFact]
    public async Task RecycledRow_SettingTitleThenUrl_StartsOneFetchForTheFinalUrl()
    {
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Image());
        using var cache = new LogoCache(new HttpClient(handler), _dir);
        LogoCache.Shared = cache;
        var logo = new ChannelLogo { Width = 40, Height = 40, Title = "Old Channel", Url = "http://l/old.png" };
        var window = new Window { Content = logo };
        window.Show();
        await Settle(() => handler.Urls.Count == 1);
        var before = cache.RequestCount;

        logo.Title = "New Channel";
        logo.Url = "http://l/new.png";
        await Settle(() => handler.Urls.Count == 2);

        Assert.Equal(before + 1, cache.RequestCount);
        Assert.Equal("http://l/new.png", handler.Urls[^1]);
        window.Close();
    }

    [AvaloniaFact]
    public async Task SameColourTitles_ShareOneBrush()
    {
        LogoCache.Shared = null;
        var a = new ChannelLogo { Title = "UK: BBC One" };
        var b = new ChannelLogo { Title = "US: BBC One" };
        var window = new Window { Content = new StackPanel { Children = { a, b } } };
        window.Show();
        await Settle(() => a.Background is not null && b.Background is not null);

        Assert.Same(a.Background, b.Background);
        window.Close();
    }

    private static async Task Settle(Func<bool> done)
    {
        for (var i = 0; i < 1000 && !done(); i++) // up to ~10 s: a failure guard, not a timing assertion
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.True(done());
    }
}
