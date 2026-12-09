using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.BackgroundWork;
using MusicHoarder.Api.BackgroundWork.Charts;
using MusicHoarder.Api.Persistence;

namespace MusicHoarder.Api.Tests.BackgroundWork;

public class BackgroundWorkEndpointTests
{
    private static async Task<JsonDocument> Read(IResult result)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
        };
        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return await JsonDocument.ParseAsync(context.Response.Body);
    }

    [Fact]
    public void Every_job_id_has_exactly_one_insight()
    {
        using var harness = new BackgroundWorkHarness();
        using var scope = harness.Scope();

        var ids = scope.ServiceProvider.GetServices<IBackgroundJobInsight>().Select(i => i.Id).ToList();

        Assert.Equal(BackgroundJobIds.All.OrderBy(i => i), ids.OrderBy(i => i));
    }

    [Fact]
    public async Task The_list_answers_every_job_in_the_pipeline_pages_order_with_a_14_day_trend()
    {
        using var harness = new BackgroundWorkHarness();
        using var scope = harness.Scope();

        var result = await BackgroundWorkEndpoints.GetSummaries(
            scope.ServiceProvider.GetServices<IBackgroundJobInsight>(),
            NullLogger<IBackgroundJobInsight>.Instance,
            CancellationToken.None);

        using var doc = await Read(result);
        var jobs = doc.RootElement.GetProperty("jobs").EnumerateArray().ToList();
        Assert.Equal(BackgroundJobIds.All, jobs.Select(j => j.GetProperty("id").GetString()));
        Assert.All(jobs, j => Assert.Equal(14, j.GetProperty("trend").GetArrayLength()));
        Assert.All(jobs, j => Assert.False(string.IsNullOrWhiteSpace(j.GetProperty("stateLabel").GetString())));
    }

    [Theory]
    [InlineData(BackgroundJobIds.Lyrics)]
    [InlineData(BackgroundJobIds.TranscriptionAllowance)]
    [InlineData(BackgroundJobIds.CoverArt)]
    [InlineData(BackgroundJobIds.MusicVideos)]
    [InlineData(BackgroundJobIds.MusicVideoDownloads)]
    [InlineData(BackgroundJobIds.QualityGrading)]
    [InlineData(BackgroundJobIds.EnrichmentRetries)]
    [InlineData(BackgroundJobIds.AlbumFillAndFollows)]
    [InlineData(BackgroundJobIds.AudioAssets)]
    public async Task A_job_on_an_empty_library_still_describes_itself_with_panels(string id)
    {
        using var harness = new BackgroundWorkHarness();
        using var scope = harness.Scope();

        var result = await BackgroundWorkEndpoints.GetDetail(id, scope.ServiceProvider.GetServices<IBackgroundJobInsight>(), CancellationToken.None);

        using var doc = await Read(result);
        Assert.Equal(id, doc.RootElement.GetProperty("summary").GetProperty("id").GetString());
        var panels = doc.RootElement.GetProperty("panels").EnumerateArray().ToList();
        Assert.NotEmpty(panels);
        Assert.All(panels, p => Assert.Contains(p.GetProperty("kind").GetString(), new[] { "breakdown", "series", "library-map", "bars", "figures" }));
    }

    [Fact]
    public async Task An_unknown_job_is_a_404()
    {
        using var harness = new BackgroundWorkHarness();
        using var scope = harness.Scope();

        var result = await BackgroundWorkEndpoints.GetDetail("nope", scope.ServiceProvider.GetServices<IBackgroundJobInsight>(), CancellationToken.None);

        Assert.IsType<NotFound>(result);
    }

    private sealed class Broken(string id) : IBackgroundJobInsight
    {
        public string Id => id;
        public Task<BackgroundJobSummaryDto> SummarizeAsync(CancellationToken ct) => throw new InvalidOperationException("boom");
        public Task<BackgroundJobDetailDto> DescribeAsync(CancellationToken ct) => throw new InvalidOperationException("boom");
    }

    [Fact]
    public async Task One_job_that_cannot_be_read_does_not_blank_the_list()
    {
        using var harness = new BackgroundWorkHarness();
        using var scope = harness.Scope();
        var insights = scope.ServiceProvider.GetServices<IBackgroundJobInsight>()
            .Where(i => i.Id != BackgroundJobIds.CoverArt)
            .Append(new Broken(BackgroundJobIds.CoverArt));

        var result = await BackgroundWorkEndpoints.GetSummaries(
            insights, NullLogger<IBackgroundJobInsight>.Instance, CancellationToken.None);

        using var doc = await Read(result);
        var jobs = doc.RootElement.GetProperty("jobs").EnumerateArray().ToList();
        Assert.Equal(BackgroundJobIds.All.Count, jobs.Count);
        var cover = jobs.Single(j => j.GetProperty("id").GetString() == BackgroundJobIds.CoverArt);
        Assert.Equal("unknown", cover.GetProperty("state").GetString());
    }

    private sealed class DelayingInsight(
        string id,
        Func<MusicHoarderDbContext, CancellationToken, Task<BackgroundJobSummaryDto>> run) : IBackgroundJobInsight
    {
        public string Id => id;

        public Task<BackgroundJobSummaryDto> SummarizeAsync(CancellationToken ct)
            => throw new NotSupportedException("Expected isolated DbContext overload");

        public Task<BackgroundJobSummaryDto> SummarizeAsync(MusicHoarderDbContext db, CancellationToken ct)
            => run(db, ct);

        public Task<BackgroundJobDetailDto> DescribeAsync(CancellationToken ct)
            => throw new NotSupportedException();
    }

    [Fact]
    public async Task ReadSummariesAsync_RunsProvidersConcurrentlyWithinConfiguredBound()
    {
        var dbName = Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>().UseInMemoryDatabase(dbName).Options;
        var factory = new ScopedMusicHoarderDbContextFactory(options);

        var inFlight = 0;
        var peakInFlight = 0;
        const int cap = 3;

        var insights = BackgroundJobIds.All.Select(id => (IBackgroundJobInsight)new DelayingInsight(
            id,
            async (db, ct) =>
            {
                var current = Interlocked.Increment(ref inFlight);
                int observed;
                do
                {
                    observed = peakInFlight;
                } while (current > observed && Interlocked.CompareExchange(ref peakInFlight, current, observed) != observed);

                try
                {
                    await db.Songs.AsNoTracking().CountAsync(ct);
                    await Task.Delay(40, ct);
                    var def = BackgroundJobDefinitions.All.Single(d => d.Id == id);
                    return new BackgroundJobSummaryDto(
                        def.Id, def.Title, def.Description,
                        BackgroundJobState.Idle, "Nothing to do right now.", null, null,
                        new BackgroundHeadlineDto(0, null, BackgroundFormat.Count, "", null, null),
                        new double[TimeBuckets.TrendDays], "");
                }
                finally
                {
                    Interlocked.Decrement(ref inFlight);
                }
            })).ToList();

        var reads = await BackgroundWorkEndpoints.ReadSummariesAsync(
            factory, insights, NullLogger.Instance, CancellationToken.None, maxConcurrency: cap);

        Assert.InRange(peakInFlight, 2, cap);
        Assert.Equal(BackgroundJobIds.All, reads.Select(r => r.Summary.Id));
        Assert.All(reads, r => Assert.True(r.Readable));
    }

    [Fact]
    public async Task ReadSummariesAsync_ParallelExecutionIsolatesProviderErrorsAndPreservesOrder()
    {
        using var harness = new BackgroundWorkHarness();
        using var scope = harness.Scope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<MusicHoarderDbContext>>();
        var insights = scope.ServiceProvider.GetServices<IBackgroundJobInsight>()
            .Where(i => i.Id != BackgroundJobIds.CoverArt)
            .Append(new Broken(BackgroundJobIds.CoverArt))
            .ToList();

        var reads = await BackgroundWorkEndpoints.ReadSummariesAsync(
            factory, insights, NullLogger.Instance, CancellationToken.None);

        Assert.Equal(BackgroundJobIds.All, reads.Select(r => r.Summary.Id));
        var cover = reads.Single(r => r.Summary.Id == BackgroundJobIds.CoverArt);
        Assert.False(cover.Readable);
        Assert.Equal(BackgroundJobState.Unknown, cover.Summary.State);
        Assert.All(reads.Where(r => r.Summary.Id != BackgroundJobIds.CoverArt), r => Assert.True(r.Readable));
    }

    [Fact]
    public async Task ReadSummariesAsync_ParallelProvidersUseIsolatedContextsOnlyAndPreserveTenantFilter()
    {
        var ownerA = new CurrentUser(WellKnownUsers.OwnerId, "owner@test.local", UserRole.Admin, "Owner");
        var ownerB = Guid.Parse("11111111-1111-1111-1111-111111111111");
        using var harness = new BackgroundWorkHarness(caller: ownerA);
        harness.Seed(db =>
        {
            db.Songs.Add(BackgroundWorkTestData.NewSong(1, s =>
            {
                s.OwnerUserId = ownerA.Id;
                s.LibraryBuildStatus = LibraryBuildStatus.Done;
                s.DestinationPath = "/dest/album-a/1.mp3";
                s.HasCoverArt = true;
                s.EnrichedAtUtc = harness.Now.AddDays(-1);
                s.LyricsStatus = LyricsStatus.Fetched;
                s.SyncedLyrics = "[00:01.00] hi";
            }));
            db.Songs.Add(BackgroundWorkTestData.NewSong(2, s =>
            {
                s.OwnerUserId = ownerB;
                s.LibraryBuildStatus = LibraryBuildStatus.Done;
                s.DestinationPath = "/dest/album-b/2.mp3";
                s.HasCoverArt = true;
                s.EnrichedAtUtc = harness.Now.AddDays(-1);
                s.LyricsStatus = LyricsStatus.Fetched;
                s.SyncedLyrics = "[00:01.00] hi";
            }));
            db.InboxNameSuggestionSets.Add(new InboxNameSuggestionSet { OwnerUserId = ownerA.Id, ComputedAtUtc = harness.Now.AddHours(-1) });
            db.InboxNameSuggestions.Add(new InboxNameSuggestion { OwnerUserId = ownerA.Id, Kind = InboxNameSuggestionKind.ArtistSpelling, Payload = "{}" });
            db.InboxNameSuggestions.Add(new InboxNameSuggestion { OwnerUserId = ownerB, Kind = InboxNameSuggestionKind.ArtistSpelling, Payload = "{}" });
        });

        IReadOnlyList<BackgroundJobRead> sequential;
        using (var seqScope = harness.Scope())
        {
            sequential = await BackgroundWorkEndpoints.ReadSummariesAsync(
                seqScope.ServiceProvider.GetServices<IBackgroundJobInsight>(),
                NullLogger.Instance,
                CancellationToken.None);
        }

        IReadOnlyList<BackgroundJobRead> parallel;
        using (var parScope = harness.Scope())
        {
            var factory = parScope.ServiceProvider.GetRequiredService<IDbContextFactory<MusicHoarderDbContext>>();
            var insights = parScope.ServiceProvider.GetServices<IBackgroundJobInsight>().ToList();
            // Dispose the scope's shared DbContext so any provider that accidentally reads from its
            // constructor-injected context instead of the isolated one throws ObjectDisposedException.
            await parScope.ServiceProvider.GetRequiredService<MusicHoarderDbContext>().DisposeAsync();

            parallel = await BackgroundWorkEndpoints.ReadSummariesAsync(
                factory, insights, NullLogger.Instance, CancellationToken.None);
        }

        Assert.Equal(BackgroundJobIds.All, parallel.Select(r => r.Summary.Id));
        Assert.All(parallel, r => Assert.True(r.Readable));

        for (var i = 0; i < sequential.Count; i++)
        {
            Assert.Equal(sequential[i].Summary.Id, parallel[i].Summary.Id);
            Assert.Equal(sequential[i].Summary.State, parallel[i].Summary.State);
            Assert.Equal(sequential[i].Summary.StateLabel, parallel[i].Summary.StateLabel);
            Assert.Equal(sequential[i].Summary.Headline, parallel[i].Summary.Headline);
            Assert.Equal(sequential[i].Summary.Trend, parallel[i].Summary.Trend);
        }

        // Per-user global query filter: OwnerA has 1 album folder with cover and 1 inbox suggestion, not 2.
        var cover = parallel.Single(r => r.Summary.Id == BackgroundJobIds.CoverArt).Summary;
        Assert.Equal(1, cover.Headline.Value);
        Assert.Equal(1, cover.Headline.Of);
        var inbox = parallel.Single(r => r.Summary.Id == BackgroundJobIds.InboxNameSuggestions).Summary;
        Assert.Equal(1, inbox.Headline.Value);
    }
}
