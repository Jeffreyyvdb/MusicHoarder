using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using MusicHoarder.Api.Library;
using MusicHoarder.Api.Persistence;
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

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(o => o.Value);

    private static readonly Dictionary<string, string> PrivateFieldToProperty = new(StringComparer.Ordinal)
    {
        ["_fingerprint"] = nameof(SongMetadata.Fingerprint),
        ["_plainLyrics"] = nameof(SongMetadata.PlainLyrics),
        ["_syncedLyrics"] = nameof(SongMetadata.SyncedLyrics),
        ["_transcribedSyncedLyrics"] = nameof(SongMetadata.TranscribedSyncedLyrics),
        ["_transcribedPlainLyrics"] = nameof(SongMetadata.TranscribedPlainLyrics),
    };

    private sealed class Walk
    {
        public HashSet<MethodBase> Visited { get; } = [];
        public Dictionary<string, string> Reads { get; } = new(StringComparer.Ordinal);
        public int Unresolved { get; set; }
    }

    private static readonly Type[] ApiTypes = Api.GetTypes();

    private static IEnumerable<MethodBase> Implementations(MethodInfo method)
    {
        var declaring = method.DeclaringType!;
        if (declaring.IsInterface)
        {
            foreach (var type in ApiTypes.Where(t => !t.IsInterface && !t.IsAbstract))
            {
                var iface = type.GetInterfaces().FirstOrDefault(i =>
                    i == declaring || (i.IsGenericType && declaring.IsGenericType && i.GetGenericTypeDefinition() == declaring.GetGenericTypeDefinition()));
                if (iface is null)
                    continue;
                InterfaceMapping map;
                try { map = type.GetInterfaceMap(iface); }
                catch (ArgumentException) { continue; }
                for (var i = 0; i < map.InterfaceMethods.Length; i++)
                    if (map.InterfaceMethods[i].Name == method.Name
                        && map.InterfaceMethods[i].GetParameters().Length == method.GetParameters().Length)
                        yield return map.TargetMethods[i];
            }
        }
        else if (method.IsVirtual)
        {
            var root = method.GetBaseDefinition();
            foreach (var type in ApiTypes.Where(t => declaring.IsAssignableFrom(t)))
                foreach (var m in type.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                    if (m.Name == method.Name && m.GetBaseDefinition() == root)
                        yield return m;
        }
    }

    private static void Visit(MethodBase method, Walk walk, string via)
    {
        if (method is MethodInfo { IsGenericMethod: true, IsGenericMethodDefinition: false } constructed)
            method = constructed.GetGenericMethodDefinition();
        if (method.DeclaringType is { IsGenericType: true, IsGenericTypeDefinition: false } generic)
        {
            var definition = generic.GetGenericTypeDefinition();
            method = definition.GetMembers(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                .OfType<MethodBase>()
                .FirstOrDefault(m => m.MetadataToken == method.MetadataToken) ?? method;
        }
        if (!walk.Visited.Add(method))
            return;

        if (method.GetCustomAttribute<AsyncStateMachineAttribute>() is { } asyncSm)
            Visit(asyncSm.StateMachineType.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!, walk, via);
        if (method.GetCustomAttribute<IteratorStateMachineAttribute>() is { } iterSm)
            Visit(iterSm.StateMachineType.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!, walk, via);
        if (method.GetCustomAttribute<AsyncIteratorStateMachineAttribute>() is { } asyncIterSm)
            Visit(asyncIterSm.StateMachineType.GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!, walk, via);

        var body = method.GetMethodBody()?.GetILAsByteArray();
        if (body is null)
            return;
        var typeArgs = method.DeclaringType?.IsGenericType == true ? method.DeclaringType.GetGenericArguments() : null;
        var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
        var here = $"{method.DeclaringType?.Name}.{method.Name}";

        var pc = 0;
        while (pc < body.Length)
        {
            short value = body[pc++];
            if (value == 0xFE)
                value = (short)(0xFE00 | body[pc++]);
            var op = OpCodesByValue[value];
            var operandStart = pc;
            pc += op.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(body, pc),
                _ => 4,
            };
            if (op.OperandType is not (OperandType.InlineMethod or OperandType.InlineField))
                continue;
            var token = BitConverter.ToInt32(body, operandStart);

            if (op.OperandType == OperandType.InlineField)
            {
                if (op != OpCodes.Ldfld && op != OpCodes.Ldflda)
                    continue;
                FieldInfo? field;
                try { field = method.Module.ResolveField(token, typeArgs, methodArgs); }
                catch (ArgumentException) { walk.Unresolved++; continue; }
                if (field?.DeclaringType != typeof(SongMetadata))
                    continue;
                var name = field.Name.StartsWith('<') ? field.Name[1..field.Name.IndexOf('>')]
                    : PrivateFieldToProperty.GetValueOrDefault(field.Name, field.Name);
                walk.Reads.TryAdd(name, here + " <- " + via);
                continue;
            }

            MethodBase? callee;
            try { callee = method.Module.ResolveMethod(token, typeArgs, methodArgs); }
            catch (ArgumentException) { walk.Unresolved++; continue; }
            if (callee is null)
                continue;

            if (callee.DeclaringType == typeof(SongMetadata) && callee.Name.StartsWith("get_", StringComparison.Ordinal))
                walk.Reads.TryAdd(callee.Name[4..], here + " <- " + via);

            if (callee.Module.Assembly != Api)
                continue;
            Visit(callee, walk, here);
            if (callee is MethodInfo mi && (mi.IsVirtual || mi.IsAbstract) && (op == OpCodes.Callvirt || op == OpCodes.Ldvirtftn || mi.DeclaringType!.IsInterface))
                foreach (var impl in Implementations(mi))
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
                .. Named(typeof(AlbumSplitHealer), "CountSplitGroupsAsync", BindingFlags.Instance),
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
}
