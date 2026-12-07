using System.Globalization;
using Zapline.Core.Models;
using Zapline.Core.Sources.M3u;

namespace Zapline.Core.Sources.Xtream;

/// <summary>
/// Spec §4.3 live sync, hardened for slow providers that generate every answer server-side and break long ones off:
/// auth, categories (retried, partial lists kept), then ONE bulk get_live_streams. When the bulk breaks, the channels
/// already received are kept and only the incomplete categories are fetched: first from the account's M3U export
/// (get.php) if it parses cleanly, else per category, several at a time, in a stable order, each retried once, the
/// width halved on repeated failures. Channels are never emitted twice. Per-channel dead hosts are not the sync's
/// concern: playback reports them per channel.
/// <para>
/// A category that still fails after its retry is never presented as loaded: it is queued for one last pass, one at a
/// time, after a pause, and what is left is reported in <see cref="SourceStats.FailedCategories"/> (the catalog keeps
/// the old rows or marks it not loaded). A run of failures with no answer from the server at all (a network blip) trips
/// a circuit breaker: every worker pauses, the login is probed, and the sync fails if the server is still gone.
/// </para>
/// </summary>
public sealed class XtreamSourceClient(Profile profile, ProfileSecrets secrets, HttpClient http, XtreamTimeouts? timeouts = null,
    XtreamSyncOptions? options = null, TimeProvider? time = null) : ISourceClient
{
    private readonly XtreamTimeouts _timeouts = timeouts ?? XtreamTimeouts.Default;
    public const string UncategorizedKey = "uncategorized";

    private readonly XtreamSyncOptions _options = options ?? new XtreamSyncOptions();
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public Task<SourceStats> SyncAsync(ISyncSink sink, IProgress<SyncProgress>? progress, CancellationToken ct) =>
        SyncKindAsync(XtreamKind.Live, sink, progress, ct);

    /// <summary>One run of the engine for live channels, movies or series (the same machinery, spec §4.3).</summary>
    public async Task<SourceStats> SyncKindAsync(XtreamKind kind, ISyncSink sink, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        if (secrets.XtreamUsername is null || secrets.XtreamPassword is null || profile.XtreamServer is null)
        {
            throw new SourceException(SyncErrorKind.CredentialsNeeded, SyncResult.Describe(SyncErrorKind.CredentialsNeeded));
        }

        var client = new XtreamClient(http, profile.XtreamServer, secrets.XtreamUsername, secrets.XtreamPassword,
            profile.UserAgent, timeouts, _time);
        return await new Run(this, client, kind, sink, progress, ct).ExecuteAsync().ConfigureAwait(false);
    }

    /// <summary>"/live/u/p/123.ts", "/u/p/123" (also under a path prefix) to "123"; null for movies, series and anything else.</summary>
    internal static string? StreamIdFromUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var shaped = segments.Length == 3 || (segments.Length >= 4 && segments[^4].Equals("live", StringComparison.OrdinalIgnoreCase));
        if (!shaped || segments.Any(s => s.Equals("movie", StringComparison.OrdinalIgnoreCase) || s.Equals("series", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var last = segments[^1];
        var dot = last.IndexOf('.', StringComparison.Ordinal);
        var id = dot >= 0 ? last[..dot] : last;
        return id.Length > 0 && id.All(char.IsAsciiDigit) ? id : null;
    }

    /// <summary>Reports at least every <c>interval</c> and at least every 250 items, forced reports always.</summary>
    private sealed class ProgressThrottle(IProgress<SyncProgress>? target, TimeProvider time, TimeSpan interval)
    {
        private readonly object _gate = new();
        private long _lastTimestamp = time.GetTimestamp();
        private int _lastItems;

        /// <summary>The values are read inside the lock and reported inside it, so concurrent callers can't reorder reports.</summary>
        public void Offer(Func<SyncProgress> make, bool force = false)
        {
            if (target is null)
            {
                return;
            }

            lock (_gate)
            {
                var p = make();
                if (!force && p.Items - _lastItems < 250 && time.GetElapsedTime(_lastTimestamp) < interval)
                {
                    return;
                }

                _lastTimestamp = time.GetTimestamp();
                _lastItems = p.Items;
                target.Report(p);
            }
        }
    }

    /// <summary>A concurrency limit that can shrink while requests are in flight.</summary>
    private sealed class AdaptiveGate(int limit)
    {
        private readonly object _lock = new();
        private readonly Queue<TaskCompletionSource> _waiters = new();
        private int _limit = limit;
        private int _inFlight;

        public int Limit
        {
            get
            {
                lock (_lock)
                {
                    return _limit;
                }
            }
        }

        public async Task EnterAsync(CancellationToken ct)
        {
            TaskCompletionSource waiter;
            lock (_lock)
            {
                if (_inFlight < _limit)
                {
                    _inFlight++;
                    return;
                }

                waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _waiters.Enqueue(waiter);
            }

            await using var registration = ct.Register(() => waiter.TrySetCanceled(ct));
            await waiter.Task.ConfigureAwait(false);
        }

        public void Exit()
        {
            lock (_lock)
            {
                _inFlight--;
                while (_waiters.Count > 0 && _inFlight < _limit)
                {
                    if (_waiters.Dequeue().TrySetResult())
                    {
                        _inFlight++;
                    }
                }
            }
        }

        public void Halve(int minimum)
        {
            lock (_lock)
            {
                _limit = Math.Max(Math.Min(minimum, _limit), _limit / 2);
            }
        }
    }

    /// <summary>A movie or series category (100k+ items in one panel) never gets more than this for its first byte, however long the last run's count scales it.</summary>
    internal static readonly TimeSpan MaxLibraryFirstByte = TimeSpan.FromMinutes(20);

    internal static TimeSpan FirstByteAllowance(XtreamKind kind, TimeSpan floor, TimeSpan scaled)
    {
        if (kind.Kind != ItemKind.Live && scaled > MaxLibraryFirstByte)
        {
            scaled = MaxLibraryFirstByte;
        }

        return scaled > floor ? scaled : floor;
    }

    private sealed class Run(XtreamSourceClient owner, XtreamClient client, XtreamKind kind, ISyncSink sink,
        IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        private string BulkText => $"Receiving the {kind.ListText}…";
        private const string SlowText = "Server is slow, still receiving the list…";

        /// <summary>Per-category channels sort after every sequentially-numbered one (bulk list, export): base + category index x 1M + position.</summary>
        private const long PerCategoryBase = 1_000_000_000L;
        private const long PerCategoryStride = 1_000_000L;

        private readonly XtreamSyncOptions _o = owner._options;
        private readonly TimeProvider _time = owner._time;
        private readonly ProgressThrottle _throttle = new(progress, owner._time, owner._options.ProgressIntervalOrDefault);

        // Everything that talks to the sink goes through this: the workers write finished categories while the main flow is
        // still emitting categories as they are parsed.
        private readonly SemaphoreSlim _sinkLock = new(1, 1);
        private readonly Dictionary<string, int> _known = new(StringComparer.Ordinal); // category id -> index in the provider's list
        private readonly List<XtreamCategory> _categories = []; // in list order
        private readonly Dictionary<string, long> _seen = new(StringComparer.Ordinal); // stream id -> sort key of the copy written
        private readonly Dictionary<string, (string Name, long MinSort)> _others = new(StringComparer.Ordinal);
        private long _sequence; // sort keys of the sequential paths (bulk list, export)
        private int _unique; // == _seen.Count, readable from any thread
        private int _skipped;
        private int _pending; // received by the parallel pass but not yet written
        private bool _failed;
        private SourceException? _lastFailure;
        private bool _categoryListIncomplete;

        // Categories that failed their attempts: index -> (category, whatever arrived). Written, as partial, only if the last pass fails too.
        private readonly object _failedLock = new();
        private readonly SortedDictionary<int, (XtreamCategory Category, List<XtreamItem> Partial)> _failedCategories = [];

        // The circuit breaker: consecutive failures with no HTTP answer, the pause in force, and the epoch that lets an
        // attempt that began before the pause ignore its own (stale) failure.
        private readonly object _breakerLock = new();
        private int _blipFailures;
        private int _epoch;
        private TaskCompletionSource? _paused;
        private Task? _loginCheck;

        // Grouping of the bulk list: a category "finishes" when the list moves on to another one.
        private readonly HashSet<string> _finished = new(StringComparer.Ordinal);
        private string? _currentCategory;
        private bool _grouped = true;

        // The parallel pass (a worker pool fed by a queue of categories).
        private readonly object _poolLock = new();
        private System.Threading.Channels.Channel<(XtreamCategory Category, int Index)>? _queue;
        private Task[] _workers = [];
        private CancellationTokenSource? _stop;
        private AdaptiveGate? _gate;
        private int _enqueued;
        private int _completed;
        private long _bytesTotal;
        private long _poolStarted;
        private Exception? _fault;
        private volatile bool _listComplete;
        private bool _streaming;
        private bool _streamingAllowed;
        private long _listStarted;

        public async Task<SourceStats> ExecuteAsync()
        {
            progress?.Report(new SyncProgress(SyncPhase.Connecting, 0, 0, null, Noun: kind.Noun));
            await client.AuthenticateAsync(ct).ConfigureAwait(false);

            // A re-sync schedules the biggest categories first, which needs the whole list: no streaming then.
            _streamingAllowed = _o.CategoryCounts is not { Count: > 0 };
            bool? bulkUnsupported = null;
            try
            {
                await LoadCategoriesAsync().ConfigureAwait(false);
                await sink.CategoriesCompleteAsync(ct).ConfigureAwait(false);

                if (_streaming)
                {
                    // A server that dribbles the category list for a long time will not finish the bulk list either: remember
                    // that. One that merely needed a few seconds proves nothing (workers start after 3 s, to be quick, not to judge).
                    bulkUnsupported = !_o.SkipBulk && _time.GetElapsedTime(_listStarted) >= _o.BulkUnsupportedListAfterOrDefault ? true : null;
                    await FinishPoolAsync().ConfigureAwait(false);
                }
                else if (!_o.SkipBulk)
                {
                    var (ok, elapsed) = await TryBulkAsync().ConfigureAwait(false);
                    if (ok)
                    {
                        bulkUnsupported = false;
                    }
                    else
                    {
                        bulkUnsupported = elapsed >= _o.BulkUnsupportedAfterOrDefault ? true : null;
                        if (!kind.ExportFallback || !await TryExportAsync().ConfigureAwait(false))
                        {
                            await PerCategoryAsync().ConfigureAwait(false);
                        }
                    }
                }
                else
                {
                    await PerCategoryAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                await AbortPoolAsync().ConfigureAwait(false);
            }

            await RetryFailedAsync().ConfigureAwait(false);
            await WriteFailedPartialsAsync().ConfigureAwait(false);
            if (_unique == 0 && _failed)
            {
                throw _lastFailure ?? new SourceException(SyncErrorKind.Unreachable, XtreamClient.NotReachable);
            }

            await FlushOthersAsync().ConfigureAwait(false);
            _throttle.Offer(() => new SyncProgress(SyncPhase.Downloading, _unique, 0, null, Noun: kind.Noun), force: true);
            List<string> failedKeys;
            lock (_failedLock)
            {
                failedKeys = _failedCategories.Values.Select(f => f.Category.Id).ToList();
            }

            return new SourceStats(kind.Kind == ItemKind.Live ? _unique : 0, _known.Count, _skipped, 0, BulkUnsupported: bulkUnsupported,
                FailedCategories: failedKeys, CategoryListIncomplete: _categoryListIncomplete,
                Movies: kind.Kind == ItemKind.Movie ? _unique : 0, Series: kind.Kind == ItemKind.Series ? _unique : 0);
        }

        private bool Recoverable(SourceException ex) => ex.Kind != SyncErrorKind.AuthFailed && !ct.IsCancellationRequested;

        // ----- the category list (streamed) -----------------------------------------------------------------

        private async Task LoadCategoriesAsync()
        {
            _listStarted = _time.GetTimestamp();
            var received = false;
            for (var attempt = 0; attempt < 2 && !received; attempt++)
            {
                try
                {
                    await client.ReadCategoriesAsync(kind, OnCategoryAsync, bytes =>
                    {
                        PumpStreaming();
                        _throttle.Offer(() => _streaming
                            ? PoolProgress(bytesOverride: bytes)
                            : new SyncProgress(SyncPhase.Connecting, 0, bytes, null, "Getting the category list…", Noun: kind.Noun));
                    }, ct).ConfigureAwait(false);
                    received = true;
                }
                catch (SourceException ex) when (Recoverable(ex))
                {
                    // What was parsed stays (and is already with the workers); a retry only adds the categories not seen yet.
                    _failed = true;
                    _lastFailure = ex;
                    if (attempt == 0)
                    {
                        await Task.Delay(_o.RetryBackoffOrDefault, _time, ct).ConfigureAwait(false);
                    }
                }
            }

            // Both attempts broke off: what was parsed is all there is, and the catalog must not lose the rest.
            _categoryListIncomplete = !received;
            _listComplete = true;
            PumpStreaming();
        }

        private async ValueTask OnCategoryAsync(XtreamCategory c)
        {
            await _sinkLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!_known.TryAdd(c.Id, _known.Count))
                {
                    return;
                }

                _categories.Add(c);
                await sink.AddCategoryAsync(new CategoryRecord(c.Id, c.Name, _known[c.Id], Loaded: false, Kind: kind.Kind), ct).ConfigureAwait(false);
            }
            finally
            {
                _sinkLock.Release();
            }

            PumpStreaming();
            _throttle.Offer(() => _streaming
                ? PoolProgress()
                : new SyncProgress(SyncPhase.Connecting, 0, 0, null, "Getting the category list…", _categories.Count, _categories.Count,
                    TotalKnown: false, Noun: kind.Noun));
        }

        /// <summary>
        /// Starts the workers once the list has been arriving for longer than <see cref="XtreamSyncOptions.StreamWorkersAfter"/>
        /// (immediately when the bulk list is known not to work), and hands them every category parsed so far.
        /// </summary>
        private void PumpStreaming()
        {
            if (!_streamingAllowed)
            {
                return;
            }

            lock (_poolLock)
            {
                if (!_streaming)
                {
                    var after = _o.SkipBulk ? TimeSpan.Zero : _o.StreamWorkersAfterOrDefault;
                    if (_categories.Count == 0 || _time.GetElapsedTime(_listStarted) < after)
                    {
                        return;
                    }

                    StartPool();
                    _streaming = true;
                }

                while (_enqueued < _categories.Count)
                {
                    Enqueue(_categories[_enqueued], _enqueued);
                }
            }
        }

        // ----- bulk list --------------------------------------------------------------------------------------

        private async Task<(bool Ok, TimeSpan Elapsed)> TryBulkAsync()
        {
            var started = _time.GetTimestamp();
            try
            {
                _skipped += await client.ReadItemsAsync(kind, null, BulkItemAsync, ct, bytes =>
                {
                    var slow = _time.GetElapsedTime(started) >= _o.SlowAfterOrDefault;
                    _throttle.Offer(() => new SyncProgress(SyncPhase.Downloading, _unique, bytes, null, slow ? SlowText : BulkText, Noun: kind.Noun));
                }).ConfigureAwait(false);
                // A non-array body ({}, false, "") reads as zero items; with categories on offer that is a failure too.
                return (_unique > 0 || _categories.Count == 0, _time.GetElapsedTime(started));
            }
            catch (SourceException ex) when (Recoverable(ex))
            {
                _failed = true;
                _lastFailure = ex;
                return (false, _time.GetElapsedTime(started));
            }
        }

        private async ValueTask BulkItemAsync(XtreamItem s)
        {
            var key = CategoryOf(s);
            if (key != _currentCategory)
            {
                if (_currentCategory is not null)
                {
                    _finished.Add(_currentCategory);
                    await sink.MarkCategoryLoadedAsync(_currentCategory, ct).ConfigureAwait(false);
                }

                if (_finished.Contains(key))
                {
                    _grouped = false; // the list is not ordered by category: a category seen "finished" came back
                }

                _currentCategory = key;
            }

            await EmitAsync(s, _sequence, deferOther: false).ConfigureAwait(false);
        }

        private static string CategoryOf(XtreamItem s) => s.CategoryId ?? s.CategoryIds.FirstOrDefault() ?? UncategorizedKey;

        /// <summary>
        /// Writes one channel unless a copy with a lower sort key is already there (so the copy that survives does not
        /// depend on which category finished first). Sequential callers pass an increasing key and are never duplicates.
        /// </summary>
        private async ValueTask EmitAsync(XtreamItem s, long sort, bool deferOther)
        {
            var categoryKey = CategoryOf(s);
            if (!_known.ContainsKey(categoryKey))
            {
                var name = categoryKey == UncategorizedKey ? "Uncategorized" : $"Other ({categoryKey})";
                if (deferOther)
                {
                    // Created after the parallel pass, ordered by their lowest channel: the same whatever finished first.
                    _others[categoryKey] = _others.TryGetValue(categoryKey, out var o) && o.MinSort <= sort ? o : (name, sort);
                }
                else
                {
                    await AddCategoryAsync(categoryKey, name).ConfigureAwait(false);
                }
            }

            await EmitItemAsync(s, categoryKey, sort).ConfigureAwait(false);
        }

        private async ValueTask AddCategoryAsync(string key, string name)
        {
            _known[key] = _known.Count;
            await sink.AddCategoryAsync(new CategoryRecord(key, name, _known[key], Kind: kind.Kind), ct).ConfigureAwait(false);
        }

        private async ValueTask FlushOthersAsync()
        {
            foreach (var (key, (name, _)) in _others.OrderBy(o => o.Value.MinSort).ThenBy(o => o.Key, StringComparer.Ordinal).ToList())
            {
                if (!_known.ContainsKey(key))
                {
                    await AddCategoryAsync(key, name).ConfigureAwait(false);
                }
            }
        }

        /// <summary>True when this copy is the one to write: the first, or one with a lower sort key than the copy written.</summary>
        private bool Claim(string id, long sort)
        {
            if (_seen.TryGetValue(id, out var existing))
            {
                if (existing <= sort)
                {
                    return false;
                }
            }
            else
            {
                Volatile.Write(ref _unique, _unique + 1);
            }

            _seen[id] = sort;
            if (sort < PerCategoryBase)
            {
                _sequence = sort + 1;
            }

            return true;
        }

        private async ValueTask EmitChannelAsync(string streamId, string categoryKey, int? number, string name, string? logo, string? epgId,
            long sort)
        {
            if (!Claim(streamId, sort))
            {
                return;
            }

            await sink.AddChannelAsync(new ChannelRecord(streamId, categoryKey, number is > 0 ? number : null, name, logo, streamId,
                epgId, null, null, sort), ct).ConfigureAwait(false);
            Offered();
        }

        private async ValueTask EmitItemAsync(XtreamItem s, string categoryKey, long sort)
        {
            if (kind.Kind == ItemKind.Live)
            {
                await EmitChannelAsync(s.Id, categoryKey, s.Number, s.Name, s.Logo, s.EpgId, sort).ConfigureAwait(false);
                return;
            }

            if (!Claim(s.Id, sort))
            {
                return;
            }

            if (kind.Kind == ItemKind.Movie)
            {
                await sink.AddMovieAsync(new MovieRecord(s.Id, categoryKey, s.Name, s.Logo, s.Year, s.Rating, s.ContainerExtension, s.Id,
                    null, null, s.Added, sort), ct).ConfigureAwait(false);
            }
            else
            {
                await sink.AddSeriesAsync(new SeriesRecord(s.Id, categoryKey, s.Name, s.Logo, s.Year, s.Rating, s.LastModified, sort), ct)
                    .ConfigureAwait(false);
            }

            Offered();
        }

        private void Offered() =>
            _throttle.Offer(() => new SyncProgress(SyncPhase.Downloading, _unique + Volatile.Read(ref _pending), 0, null, Noun: kind.Noun));

        // ----- the account's M3U export ---------------------------------------------------------------------

        private async Task<bool> TryExportAsync()
        {
            var entries = new List<(string Id, M3uEntry Entry)>();
            var started = _time.GetTimestamp();
            M3uParseStats stats;
            try
            {
                stats = await client.ReadM3uExportAsync(owner.ProfileOf.LiveFormat, entry =>
                {
                    if (StreamIdFromUrl(entry.Url) is { } id)
                    {
                        entries.Add((id, entry));
                    }

                    return ValueTask.CompletedTask;
                }, bytes =>
                {
                    var slow = _time.GetElapsedTime(started) >= _o.SlowAfterOrDefault;
                    _throttle.Offer(() => new SyncProgress(SyncPhase.Downloading, _unique, bytes, null,
                        slow ? SlowText : "Trying the provider's playlist export…", Noun: kind.Noun));
                }, ct).ConfigureAwait(false);
            }
            catch (SourceException) when (!ct.IsCancellationRequested)
            {
                return false; // optional path: an HTTP error here (even 401/403) just means "go per category"
            }

            // Accept only a playlist that parsed fully, ended cleanly, and is at least as big as what already arrived.
            if (!stats.LooksLikeM3u || stats.EndedWithoutUrl || entries.Count == 0 || entries.Count < _unique)
            {
                return false;
            }

            var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var c in _categories)
            {
                byName.TryAdd(c.Name.Trim(), c.Id);
            }

            foreach (var (id, e) in entries)
            {
                var group = (e.GroupTitle ?? e.ExtGrp)?.Trim();
                string key;
                if (string.IsNullOrEmpty(group))
                {
                    key = UncategorizedKey;
                    if (!_known.ContainsKey(key))
                    {
                        await AddCategoryAsync(key, "Uncategorized").ConfigureAwait(false);
                    }
                }
                else if (byName.TryGetValue(group, out var matched))
                {
                    key = matched;
                }
                else
                {
                    key = "g:" + group;
                    if (!_known.ContainsKey(key))
                    {
                        await AddCategoryAsync(key, group).ConfigureAwait(false);
                    }
                }

                int? number = int.TryParse(e.TvgChno, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : null;
                await EmitChannelAsync(id, key, number, e.Name, e.TvgLogo, e.TvgId, _sequence).ConfigureAwait(false);
            }

            return true;
        }

        // ----- per-category pass ----------------------------------------------------------------------------

        /// <summary>The categories the bulk list did not deliver, fetched in parallel (biggest first on a re-sync).</summary>
        private async Task PerCategoryAsync()
        {
            // Complete = fully received in a bulk list that is ordered by category (the one being streamed when it broke is not).
            var complete = _grouped ? _finished : [];
            var todo = _categories.Select((c, i) => (Category: c, Index: i)).Where(t => !complete.Contains(t.Category.Id));
            if (_o.CategoryCounts is { Count: > 0 } counts)
            {
                // LPT: the longest jobs first minimise the time the last worker is still busy. A category not seen last
                // time has an unknown size: it goes first, so a surprise never ends up last.
                todo = todo.OrderByDescending(t => counts.TryGetValue(t.Category.Id, out var n) ? n : int.MaxValue).ThenBy(t => t.Index);
            }

            var list = todo.ToList();
            if (list.Count == 0)
            {
                return;
            }

            StartPool();
            foreach (var (category, index) in list)
            {
                Enqueue(category, index);
            }

            await FinishPoolAsync().ConfigureAwait(false);
        }

        private void StartPool()
        {
            _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _gate = new AdaptiveGate(Math.Max(1, _o.Concurrency));
            _queue = System.Threading.Channels.Channel.CreateUnbounded<(XtreamCategory, int)>(
                new System.Threading.Channels.UnboundedChannelOptions { SingleWriter = false, SingleReader = false });
            _poolStarted = _time.GetTimestamp();
            _workers = Enumerable.Range(0, Math.Max(1, _o.Concurrency)).Select(_ => Task.Run(WorkerAsync)).ToArray();
        }

        private void Enqueue(XtreamCategory category, int index)
        {
            _enqueued++;
            _queue!.Writer.TryWrite((category, index));
        }

        private async Task FinishPoolAsync()
        {
            _listComplete = true;
            _queue!.Writer.TryComplete();
            await Task.WhenAll(_workers).ConfigureAwait(false);
            if (_fault is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(_fault).Throw();
            }

            ct.ThrowIfCancellationRequested();
            PoolOffer(force: true);
        }

        /// <summary>The main flow failed or was cancelled: stop the workers and wait for them.</summary>
        private async Task AbortPoolAsync()
        {
            if (_queue is null)
            {
                return;
            }

            _queue.Writer.TryComplete();
            if (_stop is { } stop)
            {
                await stop.CancelAsync().ConfigureAwait(false);
            }

            try
            {
                await Task.WhenAll(_workers).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // the original failure is what the caller sees
            }

            _stop?.Dispose();
        }

        private SyncProgress PoolProgress(long? bytesOverride = null)
        {
            var completed = Volatile.Read(ref _completed);
            var total = Volatile.Read(ref _enqueued);
            var known = _listComplete;
            TimeSpan? remaining = null;
            if (known && completed >= 20 && total > completed)
            {
                remaining = _time.GetElapsedTime(_poolStarted) * ((double)(total - completed) / completed);
            }

            return new SyncProgress(SyncPhase.Downloading, _unique + Volatile.Read(ref _pending),
                bytesOverride ?? Interlocked.Read(ref _bytesTotal), null, kind.Step, completed, total,
                Remaining: remaining, TotalKnown: known, Noun: kind.Noun);
        }

        private void PoolOffer(bool force = false) => _throttle.Offer(() => PoolProgress(), force);

        private async Task WorkerAsync()
        {
            var token = _stop!.Token;
            try
            {
                await foreach (var (category, index) in _queue!.Reader.ReadAllAsync(token).ConfigureAwait(false))
                {
                    var (list, ok) = await FetchAsync(category, token).ConfigureAwait(false);
                    if (ok)
                    {
                        await WriteCategoryAsync(category, index, list, true, token).ConfigureAwait(false);
                    }
                    else
                    {
                        RecordFailed(category, index, list);
                    }

                    Interlocked.Increment(ref _completed);
                    PoolOffer(force: true);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // stopped by the main flow or by another worker's fault
            }
            catch (Exception ex)
            {
                Interlocked.CompareExchange(ref _fault, ex, null);
                await _stop.CancelAsync().ConfigureAwait(false);
            }
        }

        /// <summary>A category that failed its attempts: nothing is written (and nothing marked loaded) until the last pass has had its go.</summary>
        private void RecordFailed(XtreamCategory category, int index, List<XtreamItem> partial)
        {
            Interlocked.Add(ref _pending, -partial.Count); // not counted while it is only a fragment
            lock (_failedLock)
            {
                _failedCategories[index] = (category, partial);
            }
        }

        /// <summary>
        /// One last go at every category that failed: one at a time, after a pause (a server that is struggling needs
        /// air, and a blip is over by then). Whatever still fails stays in <see cref="_failedCategories"/>.
        /// </summary>
        private async Task RetryFailedAsync()
        {
            (int Index, XtreamCategory Category)[] todo;
            lock (_failedLock)
            {
                todo = _failedCategories.Select(f => (f.Key, f.Value.Category)).ToArray();
            }

            if (todo.Length == 0)
            {
                return;
            }

            await Task.Delay(_o.RetryPassPauseOrDefault, _time, ct).ConfigureAwait(false);
            _gate = new AdaptiveGate(1);
            for (var i = 0; i < todo.Length; i++)
            {
                var (index, category) = todo[i];
                var position = i;
                _throttle.Offer(() => new SyncProgress(SyncPhase.Downloading, _unique + Volatile.Read(ref _pending), Interlocked.Read(ref _bytesTotal),
                    null, "Retrying the categories that failed", position, todo.Length, Noun: kind.Noun), force: true);
                var (list, ok) = await FetchAsync(category, ct).ConfigureAwait(false);
                if (!ok)
                {
                    lock (_failedLock)
                    {
                        _failedCategories[index] = (category, list); // the newest fragment
                    }

                    Interlocked.Add(ref _pending, -list.Count);
                    continue;
                }

                await WriteCategoryAsync(category, index, list, true, ct).ConfigureAwait(false);
                lock (_failedLock)
                {
                    _failedCategories.Remove(index);
                }
            }
        }

        /// <summary>What a still-failed category did deliver is written (a partial list beats none), but never marked loaded.</summary>
        private async Task WriteFailedPartialsAsync()
        {
            (int Index, XtreamCategory Category, List<XtreamItem> Partial)[] failed;
            lock (_failedLock)
            {
                failed = _failedCategories.Select(f => (f.Key, f.Value.Category, f.Value.Partial)).ToArray();
            }

            foreach (var (index, category, partial) in failed)
            {
                Interlocked.Add(ref _pending, partial.Count); // WriteCategoryAsync takes them off again
                await WriteCategoryAsync(category, index, partial, false, ct).ConfigureAwait(false);
            }
        }

        private int _consecutiveFailures;

        /// <summary>How long a category may take to send its first byte: a panel builds the whole answer first, about 0.27 s per channel.</summary>
        private TimeSpan FirstByteFor(XtreamCategory category)
        {
            var floor = owner._timeouts.FirstByteOrDefault;
            var scaled = _o.CategoryCounts is { } counts && counts.TryGetValue(category.Id, out var n)
                ? TimeSpan.FromTicks(_o.FirstBytePerChannelOrDefault.Ticks * n)
                : _o.UnknownCategoryFirstByteOrDefault;
            return FirstByteAllowance(kind, floor, scaled);
        }

        private async Task<(List<XtreamItem> List, bool Ok)> FetchAsync(XtreamCategory category, CancellationToken token)
        {
            var gate = _gate!;
            var firstByte = FirstByteFor(category);
            var list = new List<XtreamItem>();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                list = [];
                var current = list;
                long last = 0;
                SourceException? failure;
                var epoch = 0;
                await WaitWhilePausedAsync(token).ConfigureAwait(false);
                await gate.EnterAsync(token).ConfigureAwait(false);
                try
                {
                    epoch = CurrentEpoch;
                    var skipped = await client.ReadItemsAsync(kind, category.Id, s =>
                    {
                        current.Add(s);
                        Interlocked.Increment(ref _pending);
                        return ValueTask.CompletedTask;
                    }, token, bytes =>
                    {
                        Interlocked.Add(ref _bytesTotal, bytes - last);
                        last = bytes;
                        PoolOffer();
                    }, firstByte).ConfigureAwait(false);
                    Interlocked.Add(ref _skipped, skipped);
                    Interlocked.Exchange(ref _consecutiveFailures, 0);
                    NoteAnswered();
                    return (list, true);
                }
                catch (SourceException) when (token.IsCancellationRequested)
                {
                    throw new OperationCanceledException(token);
                }
                catch (SourceException ex)
                {
                    failure = ex;
                }
                finally
                {
                    gate.Exit();
                }

                _failed = true;
                _lastFailure = failure;
                if (failure.Kind == SyncErrorKind.AuthFailed)
                {
                    // 403 on one category is that category's problem. 401: is the login still good? Only then it is one too.
                    await ConfirmLoginAsync(failure).ConfigureAwait(false);
                    NoteAnswered();
                }
                else
                {
                    if (failure.ServerAnswered)
                    {
                        NoteAnswered();
                    }
                    else
                    {
                        await NoteSilenceAsync(epoch, token).ConfigureAwait(false);
                    }

                    if (Interlocked.Increment(ref _consecutiveFailures) >= 2)
                    {
                        Interlocked.Exchange(ref _consecutiveFailures, 0);
                        gate.Halve(1);
                    }
                }

                if (attempt == 0)
                {
                    Interlocked.Add(ref _pending, -list.Count); // this attempt's items are replaced by the retry's
                    await Task.Delay(_o.RetryBackoffOrDefault, _time, token).ConfigureAwait(false);
                }
            }

            return (list, false); // what the second attempt got before it broke off: kept, but the category is not complete
        }

        // ----- a 401/403 on one category ------------------------------------------------------------------------

        /// <summary>
        /// A 403 on a single category (a blocked or restricted one) is just that category failing. A 401 asks whether the
        /// login still works (once: <c>player_api.php</c> without an action); the sync only aborts when it does not.
        /// </summary>
        private Task ConfirmLoginAsync(SourceException refused)
        {
            if (refused.HttpStatus == 403)
            {
                return Task.CompletedTask;
            }

            Task check;
            lock (_breakerLock)
            {
                check = _loginCheck ??= CheckLoginAsync();
            }

            return check;
        }

        private async Task CheckLoginAsync()
        {
            try
            {
                await client.AuthenticateAsync(ct).ConfigureAwait(false);
            }
            catch (SourceException ex) when (ex.Kind is not (SyncErrorKind.AuthFailed or SyncErrorKind.AccountExpired))
            {
                // the check itself could not be made: this was not proof of a bad login
            }
        }

        // ----- circuit breaker ------------------------------------------------------------------------------

        private int CurrentEpoch
        {
            get
            {
                lock (_breakerLock)
                {
                    return _epoch;
                }
            }
        }

        private void NoteAnswered()
        {
            lock (_breakerLock)
            {
                _blipFailures = 0;
            }
        }

        private Task WaitWhilePausedAsync(CancellationToken token)
        {
            Task? wait;
            lock (_breakerLock)
            {
                wait = _paused?.Task;
            }

            return wait is null ? Task.CompletedTask : wait.WaitAsync(token);
        }

        /// <summary>
        /// A failure with no answer from the server. Enough of them in a row (from attempts that began after the last
        /// pause) trips the breaker: this caller becomes the prober, everyone else waits in <see cref="WaitWhilePausedAsync"/>.
        /// </summary>
        private async Task NoteSilenceAsync(int epoch, CancellationToken token)
        {
            TaskCompletionSource pause;
            lock (_breakerLock)
            {
                if (epoch != _epoch || _paused is not null || ++_blipFailures < Math.Max(1, _o.BreakerThreshold))
                {
                    return;
                }

                pause = _paused = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            SourceException? last = null;
            for (var probe = 0; probe < Math.Max(1, _o.BreakerProbes); probe++)
            {
                await Task.Delay(TimeSpan.FromTicks(_o.BreakerPauseOrDefault.Ticks << probe), _time, token).ConfigureAwait(false);
                try
                {
                    await client.AuthenticateAsync(token).ConfigureAwait(false);
                    lock (_breakerLock)
                    {
                        _blipFailures = 0;
                        _epoch++;
                        _paused = null;
                    }

                    pause.TrySetResult();
                    return;
                }
                catch (SourceException ex) when (!token.IsCancellationRequested)
                {
                    if (ex.Kind is SyncErrorKind.AuthFailed or SyncErrorKind.AccountExpired)
                    {
                        throw; // the server is there, and has stopped accepting this account
                    }

                    last = ex;
                }
            }

            throw last ?? new SourceException(SyncErrorKind.Unreachable, XtreamClient.NotReachable);
        }

        /// <summary>
        /// Writes a finished category at once, whatever the others are doing. Each channel's key is its category's list
        /// index and its position inside the category, so the stored order is the provider's, not the arrival order.
        /// </summary>
        private async Task WriteCategoryAsync(XtreamCategory category, int index, List<XtreamItem> list, bool ok, CancellationToken token)
        {
            await _sinkLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                var baseKey = PerCategoryBase + (index * PerCategoryStride);
                for (var pos = 0; pos < list.Count; pos++)
                {
                    await EmitAsync(list[pos], baseKey + Math.Min(pos, PerCategoryStride - 1), deferOther: true).ConfigureAwait(false);
                }

                Interlocked.Add(ref _pending, -list.Count);
                if (ok)
                {
                    await sink.MarkCategoryLoadedAsync(category.Id, token).ConfigureAwait(false);
                }
            }
            finally
            {
                _sinkLock.Release();
            }
        }
    }

    internal Profile ProfileOf => profile;
}
