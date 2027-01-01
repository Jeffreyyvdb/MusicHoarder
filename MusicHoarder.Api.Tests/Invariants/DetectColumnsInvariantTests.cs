using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Scanner;
using Xunit.Abstractions;

namespace MusicHoarder.Api.Tests.Invariants;

/// <summary>
/// "Every property a detector reads is in its DetectColumns" — settled by reading the compiled IL.
/// From each detector's entry point, every method of the API assembly it can reach is walked: direct
/// calls, constructors, delegates (ldftn), async and iterator state machines, and every
/// implementation of an interface or virtual method it calls (an over-approximation of dispatch). A
/// read is a call to a <see cref="SongMetadata"/> property getter or a load of one of its fields;
/// computed properties are followed into the columns they read. Expression trees (ldtoken) are
/// queries the database answers, not reads of a loaded row, so they are not counted.
/// </summary>
public class DetectColumnsInvariantTests(ITestOutputHelper output)
{
    private static readonly Assembly Api = typeof(SongMetadata).Assembly;

    private sealed class Walk
    {
        public HashSet<MethodBase> Visited { get; } = [];
        public Dictionary<string, string> Reads { get; } = new(StringComparer.Ordinal);
        public int Unresolved { get; set; }
    }

    private static void Visit(MethodBase method, Walk walk, string via)
    {
        method = Il.Definition(method);
        if (!walk.Visited.Add(method))
            return;

        // The async, iterator and async iterator attributes all derive from this one.
        if (method.GetCustomAttribute<StateMachineAttribute>() is { } machine)
            Visit(machine.StateMachineType.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!, walk, via);

        var here = $"{method.DeclaringType?.Name}.{method.Name}";

        foreach (var instr in Il.Read(method))
        {
            var op = instr.Op;
            if (op.OperandType is not (OperandType.InlineMethod or OperandType.InlineField))
                continue;

            if (op.OperandType == OperandType.InlineField)
            {
                if (op != OpCodes.Ldfld && op != OpCodes.Ldflda)
                    continue;
                if (instr.Operand is not FieldInfo field) { walk.Unresolved++; continue; }
                if (field.DeclaringType != typeof(SongMetadata))
                    continue;
                var name = field.Name.StartsWith('<') ? field.Name[1..field.Name.IndexOf('>')]
                    : field.Name.StartsWith('_') ? char.ToUpperInvariant(field.Name[1]) + field.Name[2..]
                    : field.Name;
                walk.Reads.TryAdd(name, here + " <- " + via);
                continue;
            }

            if (instr.Operand is not MethodBase callee) { walk.Unresolved++; continue; }

            if (callee.DeclaringType == typeof(SongMetadata) && callee.Name.StartsWith("get_", StringComparison.Ordinal))
                walk.Reads.TryAdd(callee.Name[4..], here + " <- " + via);

            if (callee.Module.Assembly != Api)
                continue;
            Visit(callee, walk, here);
            if (callee is MethodInfo mi && (mi.IsVirtual || mi.IsAbstract) && (op == OpCodes.Callvirt || op == OpCodes.Ldvirtftn || mi.DeclaringType!.IsInterface))
                foreach (var impl in Il.Implementations(Il.Definition(mi)))
                    Visit(impl, walk, here);
        }
    }

    private static readonly HashSet<string> Columns = typeof(SongMetadata)
        .GetProperties(BindingFlags.Instance | BindingFlags.Public)
        .Where(p => p.SetMethod is not null && (p.PropertyType.IsValueType || p.PropertyType == typeof(string)))
        .Select(p => p.Name)
        .ToHashSet(StringComparer.Ordinal);

    private (HashSet<string> Columns, Dictionary<string, string> Reads) ColumnsRead(params MethodBase[] entries)
    {
        var walk = new Walk();
        foreach (var entry in entries)
            Visit(entry, walk, "entry");
        var columnReads = walk.Reads.Where(r => Columns.Contains(r.Key)).ToDictionary(r => r.Key, r => r.Value);
        output.WriteLine($"{entries[0].DeclaringType!.Name}: {walk.Visited.Count} methods walked, {walk.Unresolved} unresolved tokens, columns read: {string.Join(", ", columnReads.Keys.Order())}");
        return (columnReads.Keys.ToHashSet(), columnReads);
    }

    private static MethodBase[] Named(Type type, string name, BindingFlags flags) =>
        type.GetMethods(flags | BindingFlags.Public | BindingFlags.NonPublic).Where(m => m.Name == name).ToArray<MethodBase>();

    private void AssertCovered(MethodBase[] entries, SongColumnSet set, IReadOnlyDictionary<string, string> justified)
    {
        Assert.NotEmpty(entries);
        var (read, where) = ColumnsRead(entries);
        var missing = read.Where(c => !set.Names.Contains(c) && !justified.ContainsKey(c)).Order().ToList();
        Assert.True(missing.Count == 0,
            "read but not loaded (blank on a WithOnly row):\n" + string.Join("\n", missing.Select(m => $"{m} at {where[m]}")));
        var staleJustifications = justified.Keys.Where(k => !read.Contains(k) || set.Names.Contains(k)).ToList();
        Assert.True(staleJustifications.Count == 0, "justified exceptions that no longer apply: " + string.Join(", ", staleJustifications));
    }

    [Fact]
    public void Album_duplicate_detection_reads_only_its_detect_columns() =>
        AssertCovered(Named(typeof(AlbumDuplicateDetector), "Detect", BindingFlags.Static), AlbumDuplicateDetector.DetectColumns,
            new Dictionary<string, string>());

    [Fact]
    public void Artist_duplicate_detection_reads_only_its_detect_columns() =>
        AssertCovered(Named(typeof(ArtistDuplicateService), "Detect", BindingFlags.Static), ArtistDuplicateService.DetectColumns,
            new Dictionary<string, string>());

    [Fact]
    public void Album_split_dry_run_reads_only_its_detect_columns() =>
        AssertCovered(
            [
                .. Named(typeof(AlbumSplitHealer), "DetectAsync", BindingFlags.Instance)
                    .Where(m => m.GetParameters().FirstOrDefault()?.ParameterType == typeof(IReadOnlyList<SongMetadata>)),
            ],
            AlbumSplitHealer.DetectColumns,
            new Dictionary<string, string>
            {
                [nameof(SongMetadata.Isrc)] = "copied by CaptureOriginalMetadata into Original* on a throwaway row; no Original* is read",
                [nameof(SongMetadata.MusicBrainzId)] = "same",
                [nameof(SongMetadata.SpotifyId)] = "same",
                [nameof(SongMetadata.TotalTracks)] = "same",
                [nameof(SongMetadata.OriginalMetadataCaptured)] = "only gates that capture",
                [nameof(SongMetadata.LibraryBuildStatus)] = "RestoreForeignAlbumArtistsAsync reads it after `if (!persist) continue;`, never in the dry run",
                [nameof(SongMetadata.DestinationPath)] = "RequeueForRetag, persist branch only",
            });

    [Fact]
    public void Build_time_album_election_reads_only_its_columns() =>
        AssertCovered(
            [
                .. Named(typeof(AlbumGroupKey), nameof(AlbumGroupKey.For), BindingFlags.Static)
                    .Where(m => m.GetParameters()[0].ParameterType == typeof(SongMetadata)),
                .. Named(typeof(AlbumIdentityReconciler), nameof(AlbumIdentityReconciler.Reconcile), BindingFlags.Instance),
            ],
            LibraryBuilderService.AlbumElectionColumns,
            new Dictionary<string, string>());

    [Fact]
    public void Song_duplicate_detection_reads_only_its_detect_columns() =>
        AssertCovered(
            Named(typeof(DuplicateDetectionService), nameof(DuplicateDetectionService.DetectDuplicatesAsync), BindingFlags.Instance),
            DuplicateDetectionService.DetectColumns,
            new Dictionary<string, string>());
}
