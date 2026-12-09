using Zapline.App.Services;

namespace Zapline.App.Tests;

/// <summary>An updater that never touches the network: the test sets what a check finds and how a download goes.</summary>
internal sealed class FakeUpdater : IAppUpdater
{
    public static readonly AppUpdate Update = new("0.2.1", null);

    public bool IsSupported { get; init; } = true;

    public AppUpdate? Next { get; set; }

    public Exception? CheckError { get; set; }

    public Exception? DownloadError { get; set; }

    /// <summary>When set, a download reports 40 % and then waits for it (or for cancellation).</summary>
    public TaskCompletionSource? DownloadGate { get; set; }
    public bool CompleteAfterCancel { get; init; }

    public int Checks { get; private set; }

    public int Downloads { get; private set; }
    public int DiscardedDownloads { get; private set; }

    public List<(AppUpdate Update, bool Restart)> Applied { get; } = [];

    public Task<AppUpdate?> CheckAsync(CancellationToken ct)
    {
        Checks++;
        return CheckError is { } error ? Task.FromException<AppUpdate?>(error) : Task.FromResult(Next);
    }

    public async Task DownloadAsync(AppUpdate update, IProgress<int>? progress, CancellationToken ct)
    {
        Downloads++;
        progress?.Report(40);
        if (DownloadGate is { } gate)
        {
            await gate.Task.WaitAsync(CompleteAfterCancel ? CancellationToken.None : ct);
        }

        if (DownloadError is { } error)
        {
            throw error;
        }

        progress?.Report(100);
    }

    public Task DiscardDownloadAsync(AppUpdate update)
    {
        DiscardedDownloads++;
        return Task.CompletedTask;
    }

    public void ApplyOnExit(AppUpdate update, bool restart) => Applied.Add((update, restart));
}
