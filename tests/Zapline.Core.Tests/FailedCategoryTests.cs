using System.Net;
using Zapline.Core.Models;
using Zapline.Core.Sources;
using Zapline.Core.Sources.Xtream;
using Zapline.Core.Tests.Fixtures;
using static Zapline.Core.Tests.XtreamResilientSyncTests;

namespace Zapline.Core.Tests;

/// <summary>
/// A category that cannot be fetched is never presented as an empty one (review C1/C2): it is retried in a last pass, a run
/// of failures with no answer trips a circuit breaker, and what is still missing is reported to the caller.
/// Fake servers only: nothing here contacts a provider.
/// </summary>
public sealed class FailedCategoryTests
{
    private static Task<HttpResponseMessage> BodyOk => Json(XtreamFixture.Auth());

    /// <summary>Requests to player_api.php without an action: the login and its re-checks.</summary>
    private static int Logins(AsyncFakeHandler h) =>
        h.Count(u => u.AbsolutePath.EndsWith("player_api.php", StringComparison.Ordinal) && !u.Query.Contains("action=", StringComparison.Ordinal));

    private static bool IsExport(HttpRequestMessage r) => r.RequestUri!.AbsolutePath == "/get.php";

    private static Task<HttpResponseMessage> Down() => throw new HttpRequestException("connection refused");

    [Fact]
    public async Task FailedCategory_IsNeverMarkedLoaded_AndIsReported()
    {
        var h = Handler(6, (_, _) => Status(HttpStatusCode.InternalServerError), (id, _) =>
            id == "5" ? Status(HttpStatusCode.ServiceUnavailable) : Json(Catalog.CategoryBody(id, 2)));
        var sink = new ListSink();

        var stats = await Client(h).SyncAsync(sink, null, default);

        Assert.Equal(["5"], stats.FailedCategories);
        Assert.True(stats.Incomplete);
        Assert.False(stats.CategoryListIncomplete);
        Assert.DoesNotContain("5", sink.Loaded);
        Assert.Equal(["1", "2", "3", "4", "6"], sink.Loaded.Order());
        Assert.Contains(sink.Categories, c => c.Key == "5" && !c.Loaded); // announced, never completed
    }

    [Fact]
    public async Task PartialCategory_IsWrittenButNotMarkedLoaded()
    {
        // Category 4's body breaks off after three channels, every time.
        var h = Handler(6, (_, _) => Status(HttpStatusCode.InternalServerError), (id, _) =>
            Task.FromResult(id == "4"
                ? XtreamFixture.Truncated(Catalog.CategoryBody(id, 5), 300)
                : XtreamFixture.Json(Catalog.CategoryBody(id, 2))));
        var sink = new ListSink();

        var stats = await Client(h).SyncAsync(sink, null, default);

        Assert.Equal(["4"], stats.FailedCategories);
        Assert.DoesNotContain("4", sink.Loaded);
        Assert.Contains(sink.Channels, c => c.CategoryKey == "4"); // a partial list beats none
        Assert.True(sink.Channels.Count(c => c.CategoryKey == "4") < 5);
    }

    [Fact]
    public async Task FinalPass_RetriesFailedCategories_OneAtATime()
    {
        var tries = 0;
        var h = Handler(6, (_, _) => Status(HttpStatusCode.InternalServerError), (id, _) =>
            id == "2" && Interlocked.Increment(ref tries) <= 2 ? Status(HttpStatusCode.ServiceUnavailable) : Json(Catalog.CategoryBody(id, 2)));
        var sink = new ListSink();

        var stats = await Client(h).SyncAsync(sink, null, default);

        Assert.Empty(stats.FailedCategories!);
        Assert.Equal(12, stats.Channels);
        Assert.Contains("2", sink.Loaded);
        var requestsFor2 = h.Started.Where(s => s.Url.Query.Contains("category_id=2&", StringComparison.Ordinal)
                                                  || s.Url.Query.EndsWith("category_id=2", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, requestsFor2.Count);
        Assert.Equal(1, requestsFor2[^1].InFlight); // the last pass runs at width 1
    }

    [Fact]
    public async Task EveryCategoryFailing_StillFailsTheSync()
    {
        var h = Handler(3, (_, _) => Status(HttpStatusCode.InternalServerError), (_, _) => Status(HttpStatusCode.ServiceUnavailable));

        var ex = await Assert.ThrowsAsync<SourceException>(() => Client(h).SyncAsync(new ListSink(), null, default));

        Assert.Equal(SyncErrorKind.Unreachable, ex.Kind);
    }

    // ----- the circuit breaker --------------------------------------------------------------------------------

    [Fact]
    public async Task NetworkBlip_PausesTheWorkers_ProbesTheLogin_AndLosesNothing()
    {
        var categoryCalls = 0;
        var auths = 0;
        var h = new AsyncFakeHandler((r, _) =>
        {
            if (IsExport(r))
            {
                return Status(HttpStatusCode.NotFound);
            }

            switch (XtreamFixture.Action(r))
            {
                case "":
                    Interlocked.Increment(ref auths);
                    return BodyOk;
                case "get_live_categories":
                    return Json(Catalog.Categories(12));
                case "get_live_streams" when XtreamFixture.Query(r, "category_id") is { } id:
                    // the first wave of requests hits a dead network, then it is back (the breaker's pause rides it out)
                    return Interlocked.Increment(ref categoryCalls) <= 4 ? Down() : Json(Catalog.CategoryBody(id, 2));
                default:
                    return Status(HttpStatusCode.InternalServerError);
            }
        });
        var sink = new ListSink();
        var options = Fast with { Concurrency = 4, BreakerThreshold = 4 };

        var stats = await Client(h, options).SyncAsync(sink, null, default);

        Assert.Empty(stats.FailedCategories!);
        Assert.Equal(24, stats.Channels);
        Assert.Equal(12, sink.Loaded.Count);
        Assert.Equal(2, auths); // the login, and one probe after the pause
        Assert.Equal(4 + 12 + 0, categoryCalls); // 4 lost to the blip, each category's real fetch once: nobody hammered the dead network
    }

    [Fact]
    public async Task BreakerProbeFailing_FailsTheSync_InsteadOfEmptyingTheCatalog()
    {
        var auths = 0;
        var h = new AsyncFakeHandler((r, _) =>
        {
            if (IsExport(r))
            {
                return Status(HttpStatusCode.NotFound);
            }

            switch (XtreamFixture.Action(r))
            {
                case "":
                    return Interlocked.Increment(ref auths) == 1 ? BodyOk : Down();
                case "get_live_categories":
                    return Json(Catalog.Categories(40));
                default:
                    return Down();
            }
        });
        var sink = new ListSink();

        var ex = await Assert.ThrowsAsync<SourceException>(() =>
            Client(h, Fast with { Concurrency = 4, BreakerThreshold = 4 }).SyncAsync(sink, null, default));

        Assert.Equal(SyncErrorKind.Unreachable, ex.Kind);
        Assert.Equal(3, auths); // the login and both probes
        Assert.Empty(sink.Loaded);
        Assert.True(h.CategoryRequests.Count() < 40, "the breaker must stop the drain of the category list");
    }

    [Fact]
    public async Task ServerAnswersWithErrors_DoesNotTripTheBreaker()
    {
        // Many 5xx answers in a row: the server is there (throttling, dead categories), so no pause and no probe.
        var auths = 0;
        var h = new AsyncFakeHandler((r, _) => IsExport(r) ? Status(HttpStatusCode.NotFound) : XtreamFixture.Action(r) switch
        {
            "" => Count(ref auths),
            "get_live_categories" => Json(Catalog.Categories(12)),
            "get_live_streams" when XtreamFixture.Query(r, "category_id") is { } id =>
                int.Parse(id, System.Globalization.CultureInfo.InvariantCulture) <= 10 ? Status(HttpStatusCode.ServiceUnavailable) : Json(Catalog.CategoryBody(id, 1)),
            _ => Status(HttpStatusCode.InternalServerError),
        });

        var stats = await Client(h, Fast with { BreakerThreshold = 3, BreakerPause = TimeSpan.FromSeconds(30) }).SyncAsync(new ListSink(), null, default);

        Assert.Equal(1, auths);
        Assert.Equal(10, stats.FailedCategories!.Count);
        Assert.Equal(2, stats.Channels);
    }

    private static Task<HttpResponseMessage> Count(ref int counter)
    {
        Interlocked.Increment(ref counter);
        return BodyOk;
    }

    // ----- a 401/403 on one category --------------------------------------------------------------------------

    [Fact]
    public async Task Category403_IsThatCategorysFailure_NotAnAbort()
    {
        var h = Handler(5, (_, _) => Status(HttpStatusCode.InternalServerError), (id, _) =>
            id == "3" ? Status(HttpStatusCode.Forbidden) : Json(Catalog.CategoryBody(id, 2)));
        var sink = new ListSink();

        var stats = await Client(h).SyncAsync(sink, null, default);

        Assert.Equal(["3"], stats.FailedCategories);
        Assert.Equal(8, stats.Channels);
        Assert.Equal(1, Logins(h)); // a 403 does not even re-check the login
    }

    [Fact]
    public async Task Category401_WithTheLoginStillGood_IsThatCategorysFailure()
    {
        var h = Handler(5, (_, _) => Status(HttpStatusCode.InternalServerError), (id, _) =>
            id == "3" ? Status(HttpStatusCode.Unauthorized) : Json(Catalog.CategoryBody(id, 2)));

        var stats = await Client(h).SyncAsync(new ListSink(), null, default);

        Assert.Equal(["3"], stats.FailedCategories);
        Assert.Equal(8, stats.Channels);
        Assert.Equal(2, Logins(h)); // the login, and ONE re-check
    }

    [Fact]
    public async Task Category401_WhenTheLoginNoLongerWorks_Aborts()
    {
        var auths = 0;
        var h = new AsyncFakeHandler((r, _) => IsExport(r) ? Status(HttpStatusCode.NotFound) : XtreamFixture.Action(r) switch
        {
            "" => Interlocked.Increment(ref auths) == 1 ? BodyOk : Json(XtreamFixture.Auth(auth: "0")),
            "get_live_categories" => Json(Catalog.Categories(10)),
            "get_live_streams" when XtreamFixture.Query(r, "category_id") is not null => Status(HttpStatusCode.Unauthorized),
            _ => Status(HttpStatusCode.InternalServerError),
        });

        var ex = await Assert.ThrowsAsync<SourceException>(() => Client(h).SyncAsync(new ListSink(), null, default));

        Assert.Equal(SyncErrorKind.AuthFailed, ex.Kind);
    }

    // ----- the category list ----------------------------------------------------------------------------------

    [Fact]
    public async Task CategoryListBreakingOffTwice_IsReportedAsIncomplete()
    {
        var h = Handler(8, (_, _) => Status(HttpStatusCode.InternalServerError),
            categoryList: (_, _) => Task.FromResult(XtreamFixture.Truncated(Catalog.Categories(8), 140)));
        var sink = new ListSink();

        var stats = await Client(h).SyncAsync(sink, null, default);

        Assert.True(stats.CategoryListIncomplete);
        Assert.True(stats.Incomplete);
        Assert.True(sink.Categories.Count is > 0 and < 8);
    }

    [Fact]
    public async Task CategoryListRecoveringOnTheRetry_IsComplete()
    {
        var calls = 0;
        var h = Handler(8, (_, _) => Status(HttpStatusCode.InternalServerError),
            categoryList: (_, _) => Task.FromResult(Interlocked.Increment(ref calls) == 1
                ? XtreamFixture.Truncated(Catalog.Categories(8), 140)
                : XtreamFixture.Json(Catalog.Categories(8))));

        var stats = await Client(h).SyncAsync(new ListSink(), null, default);

        Assert.False(stats.CategoryListIncomplete);
        Assert.Equal(40, stats.Channels);
    }

    // ----- the first-byte allowance of a big category -----------------------------------------------------------

    [Fact]
    public async Task BigCategory_GetsAFirstByteAllowanceScaledByItsKnownSize()
    {
        // The panel needs 300 ms before the first byte; the generic limit is 100 ms. Category 1 is known to be big.
        var clock = ClockPump.NewClock();
        var h = Handler(2, (_, _) => Status(HttpStatusCode.InternalServerError), async (id, ct) =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(300), clock, ct);
            return XtreamFixture.Json(Catalog.CategoryBody(id, 2));
        });
        var timeouts = new XtreamTimeouts(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(100));
        var options = Fast with
        {
            Concurrency = 1,
            CategoryCounts = new Dictionary<string, int> { ["1"] = 2000, ["2"] = 1 },
            FirstBytePerChannel = TimeSpan.FromMilliseconds(1), // 2 s for category 1, the 100 ms floor for category 2
            UnknownCategoryFirstByte = TimeSpan.FromMilliseconds(100),
        };

        var stats = await ClockPump.RunAsync(clock, Client(h, options, timeouts, time: clock).SyncAsync(new ListSink(), null, default));

        Assert.Equal(["2"], stats.FailedCategories); // too slow for its small allowance, even in the last pass
        Assert.Equal(2, stats.Channels);
    }

    [Fact]
    public async Task UnknownCategorySize_GetsTheGenerousDefaultAllowance()
    {
        var clock = ClockPump.NewClock();
        var h = Handler(2, (_, _) => Status(HttpStatusCode.InternalServerError), async (id, ct) =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(300), clock, ct);
            return XtreamFixture.Json(Catalog.CategoryBody(id, 2));
        });
        var timeouts = new XtreamTimeouts(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(100));

        var stats = await ClockPump.RunAsync(clock, Client(h, Fast with { Concurrency = 1 }, timeouts, time: clock).SyncAsync(new ListSink(), null, default));

        Assert.Empty(stats.FailedCategories!); // 15 minutes, not 100 ms
        Assert.Equal(4, stats.Channels);
    }
}
