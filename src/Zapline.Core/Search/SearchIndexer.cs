using Zapline.Core.Storage;

namespace Zapline.Core.Search;

/// <summary>
/// Keeps one profile's search indexes current in the background. <see cref="Schedule"/> after the database is opened and
/// after every swap; calls coalesce while a pass is running. Failures go to <see cref="BackgroundFailures"/> (search keeps
/// working through the LIKE fallback).
/// </summary>
public sealed class SearchIndexer(ProfileDatabase db) : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly object _gate = new();
    private Task _running = Task.CompletedTask;
    private bool _busy; // owned by _gate: true from Schedule's start of a pass until RunAsync decides, under the lock, to stop
    private bool _again;

    /// <summary>Raised on a pool thread after a kind's index was published.</summary>
    public event Action<string>? IndexBuilt;

    public void Schedule()
    {
        lock (_gate)
        {
            if (_cts.IsCancellationRequested)
            {
                return;
            }

            if (_busy)
            {
                _again = true; // seen by RunAsync's final check under the same lock: never lost
                return;
            }

            _busy = true;
            PassesStarted++;
            _running = Task.Run(RunAsync);
        }
    }

    /// <summary>Completes when no pass is running (tests).</summary>
    public async Task WhenIdleAsync()
    {
        while (true)
        {
            Task running;
            lock (_gate)
            {
                running = _running;
            }

            await running.ConfigureAwait(false);
            lock (_gate)
            {
                if (ReferenceEquals(running, _running) && !_busy)
                {
                    return;
                }
            }
        }
    }

    /// <summary>Passes started so far (tests: <see cref="Schedule"/> coalesces instead of starting a second pass).</summary>
    internal int PassesStarted { get; private set; }

    /// <summary>
    /// Cancels the running pass (if any) and completes once it has finished: after this, the indexer touches the database no
    /// more (review I4). Await it before the profile database is closed or deleted. Further <see cref="Schedule"/> calls do nothing.
    /// </summary>
    public async Task StopAsync()
    {
        Task running;
        lock (_gate)
        {
            if (!_cts.IsCancellationRequested)
            {
                _cts.Cancel();
            }

            running = _running;
        }

        try
        {
            await running.ConfigureAwait(false);
        }
        catch (Exception)
        {
            // RunAsync reports its own failures; stopping never throws
        }
    }

    /// <summary>Cancels without waiting (use <see cref="StopAsync"/> when the database is about to be closed or deleted).</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            if (!_cts.IsCancellationRequested)
            {
                _cts.Cancel();
            }

            if (_running.IsCompleted)
            {
                _cts.Dispose();
            }
            else
            {
                _running.ContinueWith(_ => _cts.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
    }

    private async Task RunAsync()
    {
        while (true)
        {
            foreach (var kind in SearchIndex.Kinds)
            {
                try
                {
                    if (await SearchIndex.EnsureAsync(db, kind, _cts.Token).ConfigureAwait(false))
                    {
                        RaiseIndexBuilt(kind);
                    }
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                {
                    Idle();
                    return;
                }
                catch (ObjectDisposedException)
                {
                    Idle();
                    return; // the profile database was closed (profile switch)
                }
                catch (Exception ex)
                {
                    BackgroundFailures.Report("Building the search index", ex);
                }
            }

            lock (_gate)
            {
                if (!_again || _cts.IsCancellationRequested)
                {
                    _busy = false; // decided under the lock: a Schedule after this starts a new pass
                    return;
                }

                _again = false;
            }
        }
    }

    private void RaiseIndexBuilt(string kind)
    {
        try
        {
            IndexBuilt?.Invoke(kind);
        }
        catch (Exception ex)
        {
            BackgroundFailures.Report("Handling a finished search index", ex); // a subscriber's bug, not a failed build
        }
    }

    private void Idle()
    {
        lock (_gate)
        {
            _busy = false;
            _again = false;
        }
    }
}
