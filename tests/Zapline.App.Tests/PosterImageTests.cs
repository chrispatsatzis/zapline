using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Zapline.App.Controls;
using Zapline.App.Services;

namespace Zapline.App.Tests;

public sealed class PosterImageTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "zapline-poster-tests", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        ImageCaches.Thumbs = ImageCaches.Posters = ImageCaches.Backdrops = null;
        try
        {
            Directory.Delete(_dir, true);
        }
        catch (IOException)
        {
        }
    }

    [AvaloniaFact]
    public async Task ShowsTheMonogram_ThenTheImage_FromTheCacheForItsSize()
    {
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Image());
        using var thumbs = new LogoCache(new HttpClient(handler), Path.Combine(_dir, "t"), decodeWidth: 96);
        using var posters = new LogoCache(new HttpClient(handler), Path.Combine(_dir, "p"), decodeWidth: 360);
        ImageCaches.Thumbs = thumbs;
        ImageCaches.Posters = posters;
        var poster = new PosterImage { Width = 64, Height = 96, Title = "The Matrix", Url = "http://img/m.jpg", Size = PosterSize.Poster };
        var window = new Window { Content = poster };
        window.Show();

        await Settle(() => poster.InitialsText == "TM"); // the refresh is posted at Background priority
        await Settle(() => poster.HasImage);
        Assert.Equal(1, posters.RequestCount);
        Assert.Equal(0, thumbs.RequestCount);
        window.Close();
    }

    [AvaloniaFact]
    public async Task AFailedImageKeepsTheMonogram()
    {
        var handler = new FakeHttpHandler(_ => FakeHttpHandler.Status(System.Net.HttpStatusCode.NotFound));
        using var thumbs = new LogoCache(new HttpClient(handler), Path.Combine(_dir, "t"), decodeWidth: 96);
        ImageCaches.Thumbs = thumbs;
        var poster = new PosterImage { Width = 40, Height = 60, Title = "Gone", Url = "http://img/x.jpg" };
        var window = new Window { Content = poster };
        window.Show();
        await Settle(() => thumbs.IsKnownFailure("http://img/x.jpg")); // the response has been handled, not only requested
        Dispatcher.UIThread.RunJobs();

        Assert.False(poster.HasImage);
        Assert.True(poster.IsMonogramVisible);
        window.Close();
    }

    private static async Task Settle(Func<bool> done)
    {
        for (var i = 0; i < 1000 && !done(); i++) // a failure guard, not a timing assertion (same as ChannelLogoTests)
        {
            Dispatcher.UIThread.RunJobs();
            await Task.Delay(10);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.True(done());
    }
}
