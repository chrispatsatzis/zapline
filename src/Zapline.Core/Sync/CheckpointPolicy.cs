using Zapline.Core.Sources;
using Zapline.Core.Storage;

namespace Zapline.Core.Sync;

/// <summary>
/// When a slow FIRST sync publishes a partial catalog (the user can browse while it keeps loading): never with fewer
/// than <see cref="MinChannels"/> channels; the first time once there are <see cref="FirstChannels"/> channels (and at
/// least <see cref="FirstMinElapsed"/> has passed, so quick syncs never churn) or <see cref="FirstAfter"/> after the
/// source finished listing its categories; then every <see cref="Interval"/> or <see cref="EveryChannels"/> new
/// channels, never closer than <see cref="MinSpacing"/>.
/// </summary>
public sealed record CheckpointPolicy(
    int FirstChannels = 1500,
    TimeSpan? FirstMinElapsed = null,
    TimeSpan? FirstAfter = null,
    TimeSpan? Interval = null,
    int EveryChannels = 5000,
    TimeSpan? MinSpacing = null,
    int MinChannels = 300)
{
    public TimeSpan FirstMinElapsedOrDefault => FirstMinElapsed ?? TimeSpan.FromSeconds(10);

    public TimeSpan FirstAfterOrDefault => FirstAfter ?? TimeSpan.FromSeconds(90);

    public TimeSpan IntervalOrDefault => Interval ?? TimeSpan.FromSeconds(60);

    public TimeSpan MinSpacingOrDefault => MinSpacing ?? TimeSpan.FromSeconds(10);
}

/// <param name="categoryListPending">True while the source still has a category list to receive (Xtream): the
/// "long wait" clock then starts when it completes, not at the start of the sync.</param>
internal sealed class CheckpointTrigger(CheckpointPolicy policy, TimeProvider time, bool categoryListPending = false)
{
    private readonly long _started = time.GetTimestamp();
    private long _listDone;
    private bool _listPending = categoryListPending;
    private long _last;
    private int _lastChannels;
    private bool _any;

    /// <summary>The source still has a category list to finish (Xtream): categories may be missing from staging.</summary>
    public bool ListPending => _listPending;

    /// <summary>The source has listed all its categories: the long-wait clock starts now.</summary>
    public void CategoriesComplete()
    {
        if (_listPending)
        {
            _listPending = false;
            _listDone = time.GetTimestamp();
        }
    }

    public bool Due(int channels)
    {
        if (channels <= 0 || channels < policy.MinChannels)
        {
            return false;
        }

        bool due;
        if (!_any)
        {
            var elapsed = time.GetElapsedTime(_started);
            var waited = !_listPending && time.GetElapsedTime(_listDone == 0 ? _started : _listDone) >= policy.FirstAfterOrDefault;
            due = (channels >= policy.FirstChannels && elapsed >= policy.FirstMinElapsedOrDefault) || waited;
        }
        else
        {
            var since = time.GetElapsedTime(_last);
            due = since >= policy.MinSpacingOrDefault
                  && (since >= policy.IntervalOrDefault || channels - _lastChannels >= policy.EveryChannels)
                  && channels > _lastChannels;
        }

        if (due)
        {
            _any = true;
            _last = time.GetTimestamp();
            _lastChannels = channels;
        }

        return due;
    }
}

/// <summary>
/// Forwards to the writer and asks the trigger whether a partial swap is due: after each channel, or, when the source
/// announces categories that are still loading, only when one of them completes (so a checkpoint never catches a
/// category half written).
/// </summary>
/// <remarks>
/// The trigger counts what the writer holds (staged + buffered), not what passed through here: a duplicate that replaced
/// its twin is one channel, not two. <paramref name="beforeCheckpoint"/> runs just before a partial catalog is published
/// (the account pairs its URLs refer to must be saved first), <paramref name="onCheckpoint"/> just after.
/// </remarks>
internal sealed class CheckpointingSink(CatalogWriter writer, CheckpointTrigger trigger, Func<Task> beforeCheckpoint,
    Func<Task> onCheckpoint) : ISyncSink
{
    private bool _atCategoryBoundaries;

    public ValueTask AddCategoryAsync(Models.CategoryRecord category, CancellationToken ct)
    {
        _atCategoryBoundaries |= !category.Loaded;
        return writer.AddCategoryAsync(category, ct);
    }

    public async ValueTask MarkCategoryLoadedAsync(string key, CancellationToken ct)
    {
        await writer.MarkCategoryLoadedAsync(key, ct).ConfigureAwait(false);
        await CheckpointIfDueAsync(ct).ConfigureAwait(false);
    }

    public ValueTask CategoriesCompleteAsync(CancellationToken ct)
    {
        trigger.CategoriesComplete();
        return ValueTask.CompletedTask;
    }

    public async ValueTask AddChannelAsync(Models.ChannelRecord channel, CancellationToken ct)
    {
        await writer.AddChannelAsync(channel, ct).ConfigureAwait(false);
        if (!_atCategoryBoundaries)
        {
            await CheckpointIfDueAsync(ct).ConfigureAwait(false);
        }
    }

    private async ValueTask CheckpointIfDueAsync(CancellationToken ct)
    {
        if (trigger.Due(writer.ChannelsEstimate))
        {
            await beforeCheckpoint().ConfigureAwait(false);
            await writer.CheckpointAsync(ct, keepUnlisted: trigger.ListPending).ConfigureAwait(false);
            await onCheckpoint().ConfigureAwait(false);
        }
    }
}
