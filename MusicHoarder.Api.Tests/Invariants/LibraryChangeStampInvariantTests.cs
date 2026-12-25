using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.EntityFrameworkCore.Query.Internal;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Spotify;
using Xunit.Abstractions;
using static MusicHoarder.Api.Tests.Invariants.LibraryChangeStampFixture;

namespace MusicHoarder.Api.Tests.Invariants;

/// <summary>
/// <see cref="LibraryChangeStamp"/> must move whenever <c>GET /songs</c> or <c>GET /api/albums</c>
/// would answer differently for the same caller. The stamp's own statement only runs on Postgres,
/// so the checks here take it apart instead: the tables and filters it reads (from its generated
/// SQL), the tables and columns the handlers read (every query they execute, recorded), what else
/// they read (their IL call graph), and finally, row by row and column by column over a seeded
/// library, every write the stamp would not see must leave both responses byte-identical.
/// </summary>
public class LibraryChangeStampInvariantTests(ITestOutputHelper output)
{
    private static readonly MethodBase[] Handlers =
    [
        typeof(SongsEndpoints).GetMethod(nameof(SongsEndpoints.ListSongs), Il.All)!,
        typeof(AlbumsEndpoints).GetMethod(nameof(AlbumsEndpoints.ListAlbums), Il.All)!,
    ];

    private static string StampSql()
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseNpgsql("Host=invalid.invalid;Database=none")
            .Options;
        using var db = new MusicHoarderDbContext(options);
        var build = typeof(LibraryChangeStamp).GetMethod("BuildSql", Il.All)!;
        return (string)build.Invoke(null, [db])!;
    }

    internal static bool StampCovers(
        object row, Guid caller, IReadOnlyCollection<Guid> grantors, Func<int, SongMetadata?> song, Func<int, WishlistSource?> source) => row switch
        {
            SongMetadata s => s.OwnerUserId == caller || grantors.Contains(s.OwnerUserId),
            SongMusicVideo v => song(v.SongId) is { } s && (s.OwnerUserId == caller || grantors.Contains(s.OwnerUserId)),
            WishlistSource w => w.OwnerUserId == caller,
            WishlistSourceTrack st => source(st.WishlistSourceId)?.OwnerUserId == caller,
            WishlistItem i => i.OwnerUserId == caller && i.DownloadedSongId != null,
            SpotifyTrackLibraryMatch m => m.OwnerUserId == caller && m.Source == SpotifyLibraryComparisonService.SourceLikedSync && m.SpotifyAddedAtUtc != null,
            LibraryShareGrant g => g.GranteeUserId == caller,
            User u => grantors.Contains(u.Id),
            UserSongState t => t.UserId == caller,
            _ => false,
        };

    internal static readonly Type[] StampTables =
    [
        typeof(SongMetadata), typeof(SongMusicVideo), typeof(WishlistSource), typeof(WishlistSourceTrack), typeof(WishlistItem),
        typeof(SpotifyTrackLibraryMatch), typeof(LibraryShareGrant), typeof(User), typeof(UserSongState),
    ];

    [Fact]
    public void The_coverage_model_is_the_stamps_own_sql()
    {
        var sql = System.Text.RegularExpressions.Regex.Replace(
            StampSql().Replace(SnapshotCache.ServerRunSql, "", StringComparison.Ordinal), @"\s+", " ");
        output.WriteLine(sql);
        string[] fragments =
        [
            "FROM \"Songs\" s WHERE s.\"OwnerUserId\" = ANY (@owners)",
            "FROM \"SongMusicVideos\" v JOIN \"Songs\" s ON s.\"Id\" = v.\"SongId\" WHERE s.\"OwnerUserId\" = ANY (@owners)",
            "FROM \"WishlistSources\" w WHERE w.\"OwnerUserId\" = @caller",
            "FROM \"WishlistSourceTracks\" st JOIN \"WishlistSources\" ws ON ws.\"Id\" = st.\"WishlistSourceId\" WHERE ws.\"OwnerUserId\" = @caller",
            "FROM \"WishlistItems\" i WHERE i.\"OwnerUserId\" = @caller AND i.\"DownloadedSongId\" IS NOT NULL",
            "FROM \"SpotifyTrackLibraryMatches\" m WHERE m.\"OwnerUserId\" = @caller AND m.\"Source\" = @likedSync AND m.\"SpotifyAddedAtUtc\" IS NOT NULL",
            "FROM \"LibraryShareGrants\" g WHERE g.\"GranteeUserId\" = @caller",
            "FROM \"Users\" u WHERE u.\"Id\" = ANY (@grantors)",
            "FROM \"UserSongStates\" t WHERE t.\"UserId\" = @caller",
        ];
        foreach (var f in fragments)
            Assert.True(sql.Contains(f, StringComparison.Ordinal), $"stamp SQL lacks: {f}");
        Assert.Equal(fragments.Length, System.Text.RegularExpressions.Regex.Count(sql, "\\(SELECT "));
        Assert.Contains("RowVersions\"", sql.Replace("\"ListVersion\"", "RowVersions\""), StringComparison.Ordinal);
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Count(sql, "\"ListVersion\""));
    }

    private sealed record Reads(HashSet<Type> Roots, HashSet<(Type Entity, string Member)> Members);

    private static async Task<Reads> CaptureReadsAsync()
    {
        var options = NewDatabase(RecordingQueryCompiler.Install);
        var sink = new List<Expression>();
        RecordingQueryCompiler.Sink.Value = sink;
        try
        {
            await ResponsesAsync(options, CallerA);
            await ResponsesAsync(options, CallerM);
        }
        finally
        {
            RecordingQueryCompiler.Sink.Value = null;
        }

        await using var db = new MusicHoarderDbContext(options);
        var entityTypes = db.Model.GetEntityTypes().Select(e => e.ClrType).ToHashSet();
        var visitor = new ReadCollector(entityTypes);
        foreach (var e in sink) visitor.Visit(e);
        Assert.True(sink.Count >= 10, $"recorded only {sink.Count} queries");
        return new Reads(visitor.Roots, visitor.Members);
    }

    private sealed class ReadCollector(HashSet<Type> entityTypes) : ExpressionVisitor
    {
        public HashSet<Type> Roots { get; } = [];
        public HashSet<(Type, string)> Members { get; } = [];

        protected override Expression VisitExtension(Expression node)
        {
            if (node is EntityQueryRootExpression root) Roots.Add(root.EntityType.ClrType);
            return node.CanReduce ? base.VisitExtension(node) : node;
        }

        protected override Expression VisitMember(MemberExpression node)
        {
            var owner = node.Expression?.Type;
            if (owner is not null && entityTypes.Contains(owner))
            {
                Members.Add((owner, node.Member.Name));
                var target = node.Type.IsGenericType ? node.Type.GetGenericArguments()[0] : node.Type;
                if (entityTypes.Contains(target)) Roots.Add(target);
            }
            return base.VisitMember(node);
        }
    }

    [Fact]
    public async Task The_handlers_read_only_tables_the_stamp_reads()
    {
        var reads = await CaptureReadsAsync();
        output.WriteLine("roots: " + string.Join(", ", reads.Roots.Select(t => t.Name).Order()));
        var outside = reads.Roots.Except(StampTables).Select(t => t.Name).ToList();
        Assert.True(outside.Count == 0, "the lists read tables the stamp does not: " + string.Join(", ", outside));
    }

    [Fact]
    public async Task The_handlers_read_no_column_a_list_version_ignores()
    {
        var reads = await CaptureReadsAsync();
        var leaks = new List<string>();
        foreach (var table in RowVersions.Tables)
        {
            var ignored = table.Version(RowVersions.List).Ignored;
            leaks.AddRange(reads.Members.Where(m => m.Entity == table.Entity && ignored.Contains(m.Member))
                .Select(m => $"{table.Entity.Name}.{m.Member}"));
        }
        output.WriteLine("members: " + reads.Members.Count);
        Assert.True(leaks.Count == 0, "read but on the ListVersion ignore list: " + string.Join(", ", leaks));
    }

    private static readonly string[] ClockOrDisk =
    [
        "System.DateTime.get_Now", "System.DateTime.get_UtcNow", "System.DateTime.get_Today",
        "System.DateTimeOffset.get_Now", "System.DateTimeOffset.get_UtcNow",
        "System.TimeProvider.", "System.Environment.get_TickCount", "System.Diagnostics.Stopwatch.",
        "System.Random.", "System.Guid.NewGuid", "System.Security.Cryptography.RandomNumberGenerator.",
        "System.IO.File.", "System.IO.Directory.", "System.IO.FileInfo.", "System.IO.DirectoryInfo.",
        "System.IO.FileSystemInfo.", "System.IO.Path.Exists", "System.IO.FileStream.", "System.IO.DriveInfo.",
        "System.Environment.GetEnvironmentVariable",
    ];

    private static string Name(MemberInfo m) => $"{m.DeclaringType?.FullName}.{m.Name}";

    [Fact]
    public void Nothing_the_handlers_can_reach_reads_the_clock_the_disk_or_a_random_source()
    {
        var (reached, external) = Il.Closure(Handlers);
        output.WriteLine($"reached {reached.Count} API methods, {external.Count} external references");
        var hits = external
            .Where(e => ClockOrDisk.Any(p => Name(e.To).StartsWith(p, StringComparison.Ordinal)))
            .Select(e => $"{Il.OwnerKey(e.From)} -> {Name(e.To)}")
            .Distinct()
            .ToList();
        Assert.True(reached.Count > 20, "the call graph did not expand");
        Assert.True(hits.Count == 0, "clock/disk/random read reachable from the list handlers: " + string.Join("; ", hits));
    }

    [Fact]
    public void The_only_options_and_caller_facts_the_handlers_read_are_the_ones_the_stamp_folds_in()
    {
        var (reached, _) = Il.Closure(Handlers);
        var optionReads = reached
            .Where(m => m.Name.StartsWith("get_", StringComparison.Ordinal)
                && m.DeclaringType!.Namespace == "MusicHoarder.Api.Options")
            .Select(m => $"{m.DeclaringType!.Name}.{m.Name[4..]}")
            .Order()
            .ToList();
        Assert.Equal(["MusicEnricherOptions.DownloadDirectory", "SyncOptions.SyncedSourceDirectory"], optionReads);

        var callerReads = reached
            .Where(m => m.DeclaringType == typeof(CurrentUser) || typeof(ICurrentUserAccessor).IsAssignableFrom(m.DeclaringType))
            .Where(m => m.Name.StartsWith("get_", StringComparison.Ordinal))
            .Select(m => m.Name[4..])
            .Distinct()
            .Order()
            .ToList();
        // Besides the id, the lists read whether the caller is a member, who may not see host paths.
        Assert.True(callerReads.All(n => n is "UserId" or "Id" or "User" or "IsMember" or "Role"),
            "the lists depend on a caller fact other than their id and role: " + string.Join(", ", callerReads));
        var stampFacts = Il.Read(typeof(LibraryChangeStamp).GetMethod(nameof(LibraryChangeStamp.ComputeAsync))!.DeclaringType!
            .GetNestedTypes(Il.All).Single(t => t.Name.Contains("ComputeAsync")).GetMethod("MoveNext", Il.All)!)
            .Select(i => i.Operand).OfType<MethodInfo>().Select(Name).ToList();
        Assert.Contains(stampFacts, n => n.EndsWith("ICurrentUserAccessor.get_UserId", StringComparison.Ordinal));
        Assert.Contains(stampFacts, n => n.EndsWith("LibrarySlice.get_ShowsHostDetails", StringComparison.Ordinal));
        Assert.Contains(stampFacts, n => n.EndsWith("MusicEnricherOptions.get_DownloadDirectory", StringComparison.Ordinal));
        Assert.Contains(stampFacts, n => n.EndsWith("SyncOptions.get_SyncedSourceDirectory", StringComparison.Ordinal));
    }

    internal sealed record Mutation(string Label, Action<MusicHoarderDbContext> Apply);

    /// <summary>
    /// Every single-row edit of the seeded library: each mapped non-key property of each row of each
    /// table the stamp reads, set to each value in a small domain for its type (every other enum
    /// value, true/false, null, a shifted number or date, a different string, each of the four
    /// accounts for an id, each seeded song for a song reference), plus deleting each row and adding
    /// a copy of it under a fresh key.
    /// </summary>
    internal static List<Mutation> Mutations(MusicHoarderDbContext probe)
    {
        var list = new List<Mutation>();
        var songIds = probe.Songs.IgnoreQueryFilters().Select(s => s.Id).ToList();
        foreach (var clr in StampTables)
        {
            var entity = probe.Model.FindEntityType(clr)!;
            var rows = Rows(probe, clr);
            foreach (var row in rows)
            {
                var key = entity.FindPrimaryKey()!.Properties.Select(p => p.PropertyInfo!.GetValue(row)).ToArray();
                var rowLabel = $"{clr.Name}[{string.Join(",", key)}]";
                foreach (var prop in entity.GetProperties().Where(p => !p.IsShadowProperty() && !p.IsPrimaryKey() && p.PropertyInfo is { CanWrite: true }))
                {
                    var current = prop.PropertyInfo!.GetValue(row);
                    foreach (var value in Domain(prop, current, songIds))
                    {
                        var pi = prop.PropertyInfo;
                        list.Add(new Mutation($"{rowLabel}.{prop.Name} = {Show(value)}", db =>
                        {
                            var tracked = db.Find(clr, key)!;
                            pi.SetValue(tracked, value);
                        }));
                    }
                }
                list.Add(new Mutation($"delete {rowLabel}", db => db.Remove(db.Find(clr, key)!)));
                list.Add(new Mutation($"copy {rowLabel}", db =>
                {
                    var source = db.Find(clr, key)!;
                    var copy = Activator.CreateInstance(clr)!;
                    foreach (var p in entity.GetProperties().Where(p => !p.IsShadowProperty() && p.PropertyInfo is { CanWrite: true }))
                        p.PropertyInfo!.SetValue(copy, p.PropertyInfo.GetValue(source));
                    foreach (var p in entity.FindPrimaryKey()!.Properties)
                    {
                        var v = p.PropertyInfo!.GetValue(copy);
                        p.PropertyInfo.SetValue(copy, v switch
                        {
                            int i => i + 1000,
                            string s => s + "-copy",
                            Guid g when p.Name != nameof(SpotifyTrackLibraryMatch.OwnerUserId) => Guid.NewGuid(),
                            _ => v,
                        });
                    }
                    db.Add(copy);
                }));
            }
        }
        return list;
    }

    private static List<object> Rows(MusicHoarderDbContext db, Type clr)
    {
        var set = (IQueryable<object>)typeof(DbContext).GetMethod(nameof(DbContext.Set), Type.EmptyTypes)!
            .MakeGenericMethod(clr).Invoke(db, null)!;
        return [.. set.IgnoreQueryFilters().AsNoTracking()];
    }

    private static string Show(object? v) => v switch
    {
        null => "null",
        DateTime d => d.ToString("O"),
        string[] arr => $"[{string.Join(",", arr)}]",
        _ => v.ToString()!,
    };

    private static readonly Guid[] Accounts = [A, G, M, X];

    private static IEnumerable<object?> Domain(IProperty prop, object? current, List<int> songIds)
    {
        var type = prop.ClrType;
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        var nullable = prop.IsNullable;
        var values = new List<object?>();
        if (nullable) values.Add(null);
        if (underlying == typeof(bool)) values.AddRange([true, false]);
        else if (underlying.IsEnum) values.AddRange(Enum.GetValues(underlying).Cast<object>());
        else if (underlying == typeof(Guid)) values.AddRange(Accounts.Cast<object>());
        else if (underlying == typeof(int))
        {
            if (prop.Name.EndsWith("SongId", StringComparison.Ordinal) || prop.Name == nameof(SongMetadata.DuplicateOfId))
                values.AddRange(songIds.Cast<object>());
            else values.AddRange([current is int i ? i + 1 : 1, 0]);
        }
        else if (underlying == typeof(long)) values.Add(current is long l ? l + 1 : 1L);
        else if (underlying == typeof(double)) values.Add(current is double d ? d + 0.5 : 0.5);
        else if (underlying == typeof(float)) values.Add(current is float f ? f + 0.5f : 0.5f);
        else if (underlying == typeof(decimal)) values.Add(current is decimal m ? m + 1 : 1m);
        else if (underlying == typeof(DateTime)) values.Add(current is DateTime t ? t.AddDays(1) : new DateTime(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc));
        else if (underlying == typeof(string))
            values.AddRange([current is string s ? s + "x" : "x", current is string s2 ? s2.ToUpperInvariant() : "X", ""]);
        else if (underlying == typeof(string[]))
            values.AddRange([current is string[] a ? [.. a, "x"] : new[] { "x" }, Array.Empty<string>()]);
        else if (underlying == typeof(DateOnly)) values.Add(current is DateOnly o ? o.AddDays(1) : new DateOnly(2026, 5, 1));
        return values.Where(v => !Equals(v, current)).Distinct();
    }

    internal static IEnumerable<string> UnsupportedProperties(MusicHoarderDbContext db) =>
        StampTables.SelectMany(clr => db.Model.FindEntityType(clr)!.GetProperties()
            .Where(p => !p.IsShadowProperty() && !p.IsPrimaryKey() && p.PropertyInfo is { CanWrite: true })
            .Where(p => !Domain(p, null, [1]).Any())
            .Select(p => $"{clr.Name}.{p.Name}:{p.ClrType.Name}"));

    internal sealed record Outcome(int Total, int Covered, int Checked, int Invalid, List<string> Rejected, List<string> Misses);

    /// <summary>The (table, column) a mutation's label belongs to.</summary>
    private static string Group(string label) =>
        System.Text.RegularExpressions.Regex.Replace(label, @"\[[^\]]*\]| = .*$", "");

    /// <summary>
    /// The stamp moves for a write when it touches a row the stamp reads (before or after the write)
    /// in a column its version tracks, or changes which accounts share with the caller. Every other
    /// write must leave the caller's responses as they were.
    /// </summary>
    internal static async Task<Outcome> SweepAsync(CurrentUser caller, bool full)
    {
        var baselineOptions = NewDatabase();
        var baseline = await ResponsesAsync(baselineOptions, caller);
        List<Mutation> mutations;
        await using (var probe = new MusicHoarderDbContext(baselineOptions))
            mutations = Mutations(probe);
        if (!full) mutations = Sample(mutations);

        var before = await Snapshot.TakeAsync(baselineOptions, caller.Id);
        int covered = 0, checkedCount = 0, invalid = 0;
        var rejected = new List<string>();
        var misses = new List<string>();
        foreach (var mutation in mutations)
        {
            var options = NewDatabase();
            Snapshot after;
            await using (var db = new MusicHoarderDbContext(options))
            {
                try
                {
                    mutation.Apply(db);
                    db.SaveChanges();
                }
                catch (Exception)
                {
                    invalid++;
                    rejected.Add(mutation.Label);
                    continue;
                }
            }
            after = await Snapshot.TakeAsync(options, caller.Id);

            if (StampMoves(before, after, caller.Id))
            {
                covered++;
                continue;
            }
            checkedCount++;
            string responses;
            try
            {
                responses = await ResponsesAsync(options, caller);
            }
            catch (Exception ex)
            {
                misses.Add($"{mutation.Label}: handler threw {ex.GetType().Name}");
                continue;
            }
            if (responses != baseline) misses.Add(mutation.Label);
        }
        foreach (var group in mutations.GroupBy(m => Group(m.Label)))
            if (group.All(m => rejected.Contains(m.Label)))
                misses.Add($"{group.Key}: every sampled edit was rejected; the column went unchecked");
        return new Outcome(mutations.Count, covered, checkedCount, invalid, rejected, misses);
    }

    /// <summary>
    /// The CI-sized subset: for every (table, column) and for delete and copy, two edits chosen by a
    /// fixed hash of their label, so every column and every kind of edit is still exercised.
    /// <c>MH_INVARIANTS_FULL=1</c> runs every edit.
    /// </summary>
    private static List<Mutation> Sample(List<Mutation> all)
    {
        static uint Fnv(string text)
        {
            var h = 2166136261u;
            foreach (var c in text) h = (h ^ c) * 16777619u;
            return h;
        }
        return all.GroupBy(m => Group(m.Label))
            .SelectMany(g => g.OrderBy(m => Fnv(m.Label)).Take(2))
            .ToList();
    }

    internal static bool Full => Environment.GetEnvironmentVariable("MH_INVARIANTS_FULL") == "1";

    internal sealed record Snapshot(IReadOnlyList<Guid> Grantors, HashSet<string> Stamped)
    {
        public static async Task<Snapshot> TakeAsync(DbContextOptions<MusicHoarderDbContext> options, Guid caller)
        {
            var accessor = new Auth.TestCurrentUserAccessor(new CurrentUser(caller, "c@test.local", UserRole.Member, null));
            List<Guid> grantors;
            await using (var filtered = new MusicHoarderDbContext(options, accessor))
            {
                grantors = (await new MusicHoarder.Api.Sharing.LibraryScopeResolver(accessor, new MusicHoarder.Api.Sharing.SharedLibraryGrantResolver())
                    .ResolveAsync(filtered, default)).GrantedSlices.Select(s => s.GrantorUserId).ToList();
            }
            await using var db = new MusicHoarderDbContext(options);
            var songs = db.Songs.IgnoreQueryFilters().AsNoTracking().ToDictionary(s => s.Id);
            var sources = db.WishlistSources.IgnoreQueryFilters().AsNoTracking().ToDictionary(s => s.Id);
            var stamped = new HashSet<string>();
            foreach (var clr in StampTables)
            {
                var entity = db.Model.FindEntityType(clr)!;
                var table = RowVersions.Tables.FirstOrDefault(t => t.Entity == clr);
                var ignored = table?.Version(RowVersions.List).Ignored ?? [];
                foreach (var row in Rows(db, clr))
                {
                    if (!StampCovers(row, caller, grantors, id => songs.GetValueOrDefault(id), id => sources.GetValueOrDefault(id))) continue;
                    var tracked = entity.GetProperties()
                        .Where(p => !p.IsShadowProperty() && !ignored.Contains(p.Name))
                        .Select(p => $"{p.Name}={Show(p.PropertyInfo?.GetValue(row))}");
                    stamped.Add($"{clr.Name}|{string.Join("|", tracked)}");
                }
            }
            return new Snapshot(grantors, stamped);
        }
    }

    private static bool StampMoves(Snapshot before, Snapshot after, Guid caller) =>
        !before.Grantors.SequenceEqual(after.Grantors) || !before.Stamped.SetEquals(after.Stamped);

    [Fact]
    public async Task Every_write_the_stamp_cannot_see_leaves_the_admins_lists_unchanged()
    {
        var outcome = await SweepAsync(CallerA, Full);
        Report(outcome);
        Assert.True(outcome.Checked > 100, $"only {outcome.Checked} uncovered writes checked");
        Assert.True(outcome.Misses.Count == 0, $"{outcome.Misses.Count} writes change the admin's lists without moving the stamp: " + string.Join("; ", outcome.Misses.Take(25)));
    }

    [Fact]
    public async Task Every_write_the_stamp_cannot_see_leaves_the_members_lists_unchanged()
    {
        var outcome = await SweepAsync(CallerM, Full);
        Report(outcome);
        Assert.True(outcome.Checked > 100, $"only {outcome.Checked} uncovered writes checked");
        Assert.True(outcome.Misses.Count == 0, $"{outcome.Misses.Count} writes change the member's lists without moving the stamp: " + string.Join("; ", outcome.Misses.Take(25)));
    }

    /// <summary>
    /// The sweep is only as good as the responses it compares: one edit per stamped table that the
    /// admin's lists must show, so a response capture that went blind to a table fails here.
    /// </summary>
    [Theory]
    [InlineData("SongMetadata[1].Title = Track 1x")]
    [InlineData("SongMusicVideo[1].Status = Failed")]
    [InlineData("WishlistSource[1].Name = Mixx")]
    [InlineData("WishlistItem[1].WishlistSourceId = null")]
    [InlineData("delete WishlistSourceTrack[1]")]
    [InlineData("SpotifyTrackLibraryMatch[9c0f1e3d-7b6a-4d2e-9c8f-0a1b2c3d4e5f,sp1].SpotifyAddedAtUtc = null")]
    [InlineData("LibraryShareGrant[1].AlbumKey = sharedx")]
    [InlineData("User[11111111-1111-4111-8111-111111111111].DisplayName = Geex")]
    [InlineData("UserSongState[1].LikedAtUtc = null")]
    public async Task Each_stamped_table_has_an_edit_the_admins_lists_show(string label)
    {
        var baseline = await ResponsesAsync(NewDatabase(), CallerA);
        List<Mutation> all;
        await using (var probe = new MusicHoarderDbContext(NewDatabase()))
            all = Mutations(probe);
        var mutation = all.SingleOrDefault(m => m.Label == label);
        Assert.True(mutation is not null, $"no mutation labelled {label}; have e.g. {string.Join(" | ", all.Where(m => m.Label.StartsWith(label[..12], StringComparison.Ordinal)).Take(5).Select(m => m.Label))}");
        var options = NewDatabase();
        await using (var db = new MusicHoarderDbContext(options))
        {
            mutation!.Apply(db);
            db.SaveChanges();
        }
        Assert.NotEqual(baseline, await ResponsesAsync(options, CallerA));
    }

    [Fact]
    public async Task Every_mapped_column_of_a_stamped_table_is_perturbed()
    {
        await using var db = new MusicHoarderDbContext(NewDatabase());
        Assert.Empty(UnsupportedProperties(db));
    }

    private void Report(Outcome o) =>
        output.WriteLine($"full={Full} mutations={o.Total} stamp-moves={o.Covered} checked={o.Checked} rejected-by-ef={o.Invalid} misses={o.Misses.Count}");
}
