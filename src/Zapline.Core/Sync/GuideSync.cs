using System.Globalization;
using System.Text.Json;
using System.Xml;
using Zapline.Core.Epg;
using Zapline.Core.Models;
using Zapline.Core.Profiles;
using Zapline.Core.Sources;
using Zapline.Core.Sources.Xtream;
using Zapline.Core.Storage;

namespace Zapline.Core.Sync;

/// <summary>Guide download limits: first byte (xmltv.php is generated server-side), silence between bytes, whole import.</summary>
public sealed record EpgTimeouts(TimeSpan FirstByte, TimeSpan Idle, TimeSpan Overall)
{
    public static readonly EpgTimeouts Default = new(TimeSpan.FromMinutes(10), TimeSpan.FromSeconds(60), TimeSpan.FromMinutes(60));
}

/// <summary>
/// One guide refresh of one profile (spec §4.4, §4.5): resolve the source, stream it into <see cref="EpgWriter"/>, swap.
/// A file that breaks off after programmes arrived is kept (deviation 4). Messages are fixed text, never a URL.
/// </summary>
internal sealed class GuideSync(ProfileStore store, HttpClient http, TimeProvider time, EpgTimeouts timeouts)
{
    public const string LastSuccess = "epg_last_success";
    public const string LastResult = "epg_last_result";
    /// <summary>When the last non-cancelled attempt failed: automatic refreshes wait out a backoff after it.</summary>
    public const string LastFailure = "epg_last_failure";
    public const string TvgUrl = "m3u_tvg_url";
    public const string Step = GuideResultText.Step; // internal class: the App reads GuideResultText.Step
    public const string Noun = "programmes";
    public const string NotXmltvText = "That isn't a TV guide (XMLTV) file.";
    public const string DamagedText = "The TV guide file is damaged.";
    public const string EmptyText = "The TV guide file is empty.";
    public const string NoProgrammesText = "The TV guide had no programmes for your channels.";
    public const string StalledText = "The TV guide server stopped sending data.";
    public const string DroppedText = "The connection dropped while reading the TV guide.";
    public const string StorageText = "Couldn't save the TV guide. Check that Zapline can write to its data folder.";
    public const string FailedText = "Updating the TV guide failed.";

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<GuideResult> RunAsync(Profile profile, ProfileDatabase db, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        var started = time.GetTimestamp();
        var repo = new CatalogRepository(db);
        EpgWriter? writer = null;
        GuideResult result;
        try
        {
            progress?.Report(new SyncProgress(SyncPhase.Connecting, 0, 0, null, Step, Noun: Noun));
            var secrets = store.GetSecrets(profile);
            var source = EpgSources.Resolve(profile, secrets, await repo.GetStateAsync(TvgUrl, CancellationToken.None).ConfigureAwait(false));
            if (source is null)
            {
                result = new GuideResult(false, 0, 0, 0, 0, false, time.GetElapsedTime(started), time.GetUtcNow(),
                    Message: GuideResultText.NoSourceText, NoSource: true);
            }
            else
            {
                writer = new EpgWriter(db);
                result = await ImportAsync(profile, db, source, writer, progress, started, ct).ConfigureAwait(false);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            // Cancelled (the caller, the profile's removal or shutdown): whatever the broken read threw is not a failure.
            await TryAbortAsync(writer).ConfigureAwait(false);
            result = Failed(SyncErrorKind.Cancelled, "Updating the TV guide was cancelled.", started);
        }
        catch (SourceException ex)
        {
            await TryAbortAsync(writer).ConfigureAwait(false);
            result = Failed(ex.Kind, InGuideWords(ex).Message, started); // fixed text by construction
        }
        catch (Exception ex)
        {
            // Never ex.Message: Sqlite, IO and HTTP messages can carry paths, URLs or credentials.
            await TryAbortAsync(writer).ConfigureAwait(false);
            result = ex is Microsoft.Data.Sqlite.SqliteException or IOException or UnauthorizedAccessException or ObjectDisposedException
                ? Failed(SyncErrorKind.StorageFailed, StorageText, started)
                : Failed(SyncErrorKind.InvalidFormat, FailedText, started);
        }

        if (!result.Success)
        {
            try
            {
                await repo.SetStateAsync(LastResult, JsonSerializer.Serialize(result, Json), CancellationToken.None).ConfigureAwait(false);
                if (result.Error != SyncErrorKind.Cancelled && !result.NoSource)
                {
                    await repo.SetStateAsync(LastFailure, time.GetUtcNow().ToString("O", CultureInfo.InvariantCulture), CancellationToken.None)
                        .ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // recording the result is best effort: the caller still gets it
            }
        }

        return result;
    }

    private async Task<GuideResult> ImportAsync(Profile profile, ProfileDatabase db, EpgSource source, EpgWriter writer,
        IProgress<SyncProgress>? progress, long started, CancellationToken ct)
    {
        var accept = await EpgMap.LoadAcceptSetAsync(db, ct).ConfigureAwait(false);
        await writer.BeginAsync(ct).ConfigureAwait(false);
        var now = time.GetUtcNow();
        var offset = (long)profile.EpgOffset.TotalSeconds;
        var windowStart = now.AddDays(-1).ToUnixTimeSeconds() - offset;
        var windowEnd = now.AddDays(7).ToUnixTimeSeconds() - offset;
        var stats = new XmltvStats();
        var truncated = false;
        SourceStreams.Opened? opened = null;
        var lastReport = time.GetTimestamp();

        void Report(bool force)
        {
            if (progress is null || opened is null || (!force && time.GetElapsedTime(lastReport) < TimeSpan.FromMilliseconds(250)))
            {
                return;
            }

            lastReport = time.GetTimestamp();
            progress.Report(new SyncProgress(SyncPhase.Downloading, stats.Programmes, opened.BytesRead(), opened.Length, Step, Noun: Noun));
        }

        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        using (TimeLimit.After(limit, timeouts.Overall, time))
        {
            try
            {
                opened = await GuideDownload.OpenAsync(http, source, profile.UserAgent, timeouts, time, limit.Token).ConfigureAwait(false);
                var (stream, first) = await SourceStreams.SniffAsync(opened.Stream, limit.Token).ConfigureAwait(false);
                await using (stream.ConfigureAwait(false))
                await using (var reads = new TokenStream(stream, limit.Token))
                {
                    if (first != '<')
                    {
                        throw new SourceException(SyncErrorKind.InvalidFormat, NotXmltvText);
                    }

                    var handler = new Handler(writer, accept, () => Report(false), ct);
                    await XmltvParser.ParseAsync(reads, handler, windowStart, windowEnd, stats, limit.Token).ConfigureAwait(false);
                }
            }
            catch (NotXmltvException)
            {
                throw new SourceException(SyncErrorKind.InvalidFormat, NotXmltvText);
            }
            catch (Exception ex) when (IsCut(ex, ct))
            {
                if (stats.Programmes == 0)
                {
                    throw AsSourceException(ex);
                }

                truncated = true; // deviation 4: keep what arrived
            }
            finally
            {
                opened?.Dispose();
            }
        }

        if (stats.Channels == 0 && stats.Programmes == 0)
        {
            throw new SourceException(SyncErrorKind.InvalidFormat, EmptyText);
        }

        // An import that yields no programmes (a stub file, nothing matching the catalog) must not wipe a guide that works.
        // "Truncated" is decided by what arrived (Programmes > 0 above), never by the kind of exception.
        if (stats.Programmes == 0 && await db.ReadAsync(HasProgrammes, CancellationToken.None).ConfigureAwait(false))
        {
            throw new SourceException(SyncErrorKind.InvalidFormat, NoProgrammesText);
        }

        Report(true);
        progress?.Report(new SyncProgress(SyncPhase.Saving, stats.Programmes, 0, null, Step, Noun: Noun));
        GuideResult? built = null;
        await writer.CommitAsync(new EpgWriter.CommitOptions(truncated, windowStart, o =>
        {
            built = new GuideResult(true, o.Programmes, o.Channels, o.MatchedChannels, stats.Skipped, truncated,
                time.GetElapsedTime(started), time.GetUtcNow());
            return
            [
                new(LastResult, JsonSerializer.Serialize(built, Json)),
                new(LastSuccess, built.FinishedAt.ToString("O", CultureInfo.InvariantCulture)),
            ];
        }), ct).ConfigureAwait(false);
        return built!;
    }

    private static bool HasProgrammes(Microsoft.Data.Sqlite.SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM programmes)";
        return (long)cmd.ExecuteScalar()! == 1;
    }

    /// <summary>The download or the document broke off (not the user cancelling).</summary>
    private static bool IsCut(Exception ex, CancellationToken ct) => !ct.IsCancellationRequested && ex switch
    {
        SourceException s => s.Kind is SyncErrorKind.InvalidFormat or SyncErrorKind.Unreachable or SyncErrorKind.Timeout
                             && s.Message != NotXmltvText,
        XmlException or InvalidDataException or IOException or TimeoutException or HttpRequestException => true,
        OperationCanceledException => true, // the overall limit (the caller's own cancel is excluded above)
        _ => false,
    };

    /// <summary>
    /// Review minor 8: <c>SourceStreams</c> words its mid-stream failures for a playlist ("The playlist is corrupt or cut
    /// short."); the guide says the same in guide words. Other source texts (provider, file, HTTP status) fit as they are.
    /// </summary>
    internal static SourceException InGuideWords(SourceException s) =>
        !s.Message.Contains("playlist", StringComparison.OrdinalIgnoreCase) ? s : s.Kind switch
        {
            SyncErrorKind.InvalidFormat => new SourceException(SyncErrorKind.InvalidFormat, DamagedText, s),
            SyncErrorKind.Timeout => new SourceException(SyncErrorKind.Timeout, StalledText, s),
            _ => new SourceException(s.Kind, DroppedText, s),
        };

    private static SourceException AsSourceException(Exception ex) => ex switch
    {
        SourceException s => InGuideWords(s),
        XmlException or InvalidDataException => new SourceException(SyncErrorKind.InvalidFormat, DamagedText, ex),
        TimeoutException or OperationCanceledException => new SourceException(SyncErrorKind.Timeout, StalledText, ex),
        _ => new SourceException(SyncErrorKind.Unreachable, GuideDownload.UnreachableText, ex),
    };

    private GuideResult Failed(SyncErrorKind kind, string message, long started) =>
        new(false, 0, 0, 0, 0, false, time.GetElapsedTime(started), time.GetUtcNow(), kind, message);

    private static async Task TryAbortAsync(EpgWriter? writer)
    {
        if (writer is null)
        {
            return;
        }

        try
        {
            await writer.AbortAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            // cleanup must never mask the original outcome
        }
    }

    /// <summary>
    /// Feeds the writer. Writes use the caller's token, not the download's time limit: a limit firing mid-batch must not
    /// drop a batch that is already out of the buffer (the import then keeps what was parsed).
    /// </summary>
    private sealed class Handler(EpgWriter writer, EpgAcceptSet accept, Action report, CancellationToken writeToken) : IXmltvHandler
    {
        public ValueTask OnChannelAsync(XmltvChannel channel, CancellationToken ct)
        {
            accept.Accepts(channel); // remembered for Wants; every guide channel is stored (spec §4.4)
            return writer.AddChannelAsync(channel, writeToken);
        }

        public bool Wants(string channelId) => accept.WantsId(channelId);

        public async ValueTask OnProgrammeAsync(XmltvProgramme programme, CancellationToken ct)
        {
            await writer.AddProgrammeAsync(programme, writeToken).ConfigureAwait(false);
            report();
        }
    }
}
