using System.Diagnostics;
using MusicHoarder.Api.Discover;
using Xunit.Abstractions;

namespace MusicHoarder.Api.Tests.Discover;

public sealed class ArchiveCatalogIndexBenchmarkTests(ITestOutputHelper output)
{
    private const int CatalogSize = 10_000;
    private const int Limit = 50;
    private const int WarmupIterations = 2;
    private const int MeasuredIterations = 20;

    [Fact]
    public void CatalogIndex_Benchmark_10kPlaylists_ReducesLatencyAndAllocations()
    {
        var catalog = GenerateCatalog(CatalogSize);

        var buildAllocBefore = GC.GetAllocatedBytesForCurrentThread();
        var buildSw = Stopwatch.StartNew();
        var index = ArchiveFormat.CatalogIndex.Build(catalog);
        buildSw.Stop();
        var buildAllocBytes = GC.GetAllocatedBytesForCurrentThread() - buildAllocBefore;

        output.WriteLine($"Catalog size: {CatalogSize:N0}, Limit: {Limit}, Iterations: {MeasuredIterations}");
        output.WriteLine($"One-time index build: {buildSw.Elapsed.TotalMilliseconds:F2} ms, {buildAllocBytes:N0} B");
        output.WriteLine("");
        output.WriteLine("| Scenario | Baseline p50 (ms) | Indexed p50 (ms) | Baseline p95 (ms) | Indexed p95 (ms) | Baseline B/call | Indexed B/call | Alloc Reduction |");
        output.WriteLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");

        (string Name, string? Query)[] scenarios =
        [
            ("Blank (null)", null),
            ("Common (\"chill hits\")", "chill hits"),
            ("Diacritic (\"cafe hits\")", "cafe hits"),
            ("Rare (\"xylophone nonexistent\")", "xylophone nonexistent"),
            ("Rare tail match (\"élan tail9999\")", "élan tail9999"),
        ];

        foreach (var (name, query) in scenarios)
        {
            var expected = ArchiveFormat.Search(catalog, query, Limit);
            var actual = index.Search(query, Limit);
            Assert.Equal(expected, actual);

            var baseline = Measure(() => ArchiveFormat.Search(catalog, query, Limit));
            var indexed = Measure(() => index.Search(query, Limit));

            var allocReductionPct = baseline.AllocatedBytesPerCall > 0
                ? (1.0 - (double)indexed.AllocatedBytesPerCall / baseline.AllocatedBytesPerCall) * 100.0
                : 0.0;

            output.WriteLine(
                $"| {name} | {baseline.P50Ms:F3} | {indexed.P50Ms:F4} | {baseline.P95Ms:F3} | {indexed.P95Ms:F4} | {baseline.AllocatedBytesPerCall:N0} | {indexed.AllocatedBytesPerCall:N0} | {allocReductionPct:F2}% |");

            // Deterministic regression guard: indexed search must allocate dramatically less than baseline.
            Assert.True(
                indexed.AllocatedBytesPerCall < baseline.AllocatedBytesPerCall / 10,
                $"Expected indexed search for '{name}' to allocate <10% of baseline ({baseline.AllocatedBytesPerCall:N0} B), got {indexed.AllocatedBytesPerCall:N0} B.");
        }
    }

    private static ArchivedPlaylist[] GenerateCatalog(int count)
    {
        var rng = new Random(42);
        string[] genres = ["Chill", "Rap", "Rock", "Pop", "Indie", "Café", "Électro", "Lo-Fi", "Jazz", "Acoustic"];
        string[] moods = ["Hits", "Vibes", "Today’s", "Don't Stop", "Classics", "Workout", "Focus", "Late Night"];
        var playlists = new ArchivedPlaylist[count];

        for (var i = 0; i < count; i++)
        {
            var id = $"37i9dQZF1DX{i:00000000000}";
            var genre = genres[rng.Next(genres.Length)];
            var mood = moods[rng.Next(moods.Length)];
            var isTailRare = i == count - 1;
            var name = isTailRare ? "Élan Rare Playlist" : $"{genre} {mood} #{i}";
            var description = isTailRare
                ? "Special tail9999 archive entry"
                : $"Curated {genre.ToLowerInvariant()} and {mood.ToLowerInvariant()} tracks for every day.";
            var followers = isTailRare ? 1L : rng.Next(10, 5_000_000);

            playlists[i] = new ArchivedPlaylist(
                id,
                name,
                description,
                followers,
                "Spotify",
                $"snap-{i}",
                "https://example.test/archive");
        }

        return playlists;
    }

    private static Measurement Measure(Func<IReadOnlyList<ArchivedPlaylist>> action)
    {
        for (var i = 0; i < WarmupIterations; i++)
            _ = action();

        var durationsMs = new double[MeasuredIterations];
        var sw = new Stopwatch();

        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredIterations; i++)
        {
            sw.Restart();
            _ = action();
            sw.Stop();
            durationsMs[i] = sw.Elapsed.TotalMilliseconds;
        }
        var totalAlloc = GC.GetAllocatedBytesForCurrentThread() - allocBefore;

        Array.Sort(durationsMs);
        var p50 = durationsMs[MeasuredIterations / 2];
        var p95Index = (int)Math.Ceiling(MeasuredIterations * 0.95) - 1;
        var p95 = durationsMs[Math.Clamp(p95Index, 0, MeasuredIterations - 1)];

        return new Measurement(p50, p95, totalAlloc / MeasuredIterations);
    }

    private readonly record struct Measurement(double P50Ms, double P95Ms, long AllocatedBytesPerCall);
}
