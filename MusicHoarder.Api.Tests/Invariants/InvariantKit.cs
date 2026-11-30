using System.Reflection;
using System.Reflection.Emit;

namespace MusicHoarder.Api.Tests.Invariants;

/// <summary>Enumeration and IL-reading helpers shared by the invariant checkers.</summary>
internal static class InvariantKit
{
    /// <summary>Set MH_INVARIANTS_DEEP=1 to run every checker at its full bound instead of its CI bound.</summary>
    public static bool Deep => Environment.GetEnvironmentVariable("MH_INVARIANTS_DEEP") == "1";

    /// <summary>Every sequence of length 0..<paramref name="maxLength"/> over <paramref name="domain"/>.</summary>
    public static IEnumerable<T[]> Sequences<T>(IReadOnlyList<T> domain, int maxLength)
    {
        for (var length = 0; length <= maxLength; length++)
        {
            var index = new int[length];
            while (true)
            {
                yield return index.Select(i => domain[i]).ToArray();
                var position = length - 1;
                while (position >= 0 && ++index[position] == domain.Count)
                {
                    index[position] = 0;
                    position--;
                }
                if (position < 0)
                    break;
            }
        }
    }

    /// <summary>Every multiset of size exactly <paramref name="size"/> over <paramref name="domain"/>, as a non-decreasing index sequence.</summary>
    public static IEnumerable<T[]> Multisets<T>(IReadOnlyList<T> domain, int size)
    {
        if (domain.Count == 0)
        {
            if (size == 0) yield return [];
            yield break;
        }
        var index = new int[size];
        while (true)
        {
            yield return index.Select(i => domain[i]).ToArray();
            var position = size - 1;
            while (position >= 0 && index[position] == domain.Count - 1)
                position--;
            if (position < 0)
                yield break;
            index[position]++;
            for (var p = position + 1; p < size; p++)
                index[p] = index[position];
        }
    }

    /// <summary>Every permutation of <paramref name="items"/> (duplicates included, so n! of them).</summary>
    public static IEnumerable<T[]> Permutations<T>(IReadOnlyList<T> items)
    {
        var a = items.ToArray();
        var c = new int[a.Length];
        yield return (T[])a.Clone();
        var i = 0;
        while (i < a.Length)
        {
            if (c[i] < i)
            {
                var j = i % 2 == 0 ? 0 : c[i];
                (a[j], a[i]) = (a[i], a[j]);
                yield return (T[])a.Clone();
                c[i]++;
                i = 0;
            }
            else
            {
                c[i] = 0;
                i++;
            }
        }
    }

    /// <summary>Every subset of <paramref name="items"/>.</summary>
    public static IEnumerable<T[]> Subsets<T>(IReadOnlyList<T> items)
    {
        for (var mask = 0; mask < 1 << items.Count; mask++)
            yield return items.Where((_, i) => (mask & (1 << i)) != 0).ToArray();
    }

    private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(o => o.Value);

    private const BindingFlags Everything =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    /// <summary>
    /// Every method, constructor, field and type token that the IL of <paramref name="type"/> and of all
    /// its nested types (closures, local functions, iterator and async state machines) refers to.
    /// </summary>
    public static IReadOnlyList<(MethodBase Site, MemberInfo Target)> ReferencedMembers(Type type)
    {
        var found = new List<(MethodBase, MemberInfo)>();
        foreach (var t in WithNested(type))
        {
            foreach (var method in t.GetMethods(Everything).Cast<MethodBase>().Concat(t.GetConstructors(Everything)))
            {
                var il = method.GetMethodBody()?.GetILAsByteArray();
                if (il is null) continue;
                var typeArgs = t.IsGenericType ? t.GetGenericArguments() : null;
                var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
                var i = 0;
                while (i < il.Length)
                {
                    short value = il[i++];
                    if (value == 0xFE)
                        value = unchecked((short)(0xFE00 | il[i++]));
                    var op = OpCodesByValue[value];
                    switch (op.OperandType)
                    {
                        case OperandType.InlineNone:
                            break;
                        case OperandType.ShortInlineBrTarget:
                        case OperandType.ShortInlineI:
                        case OperandType.ShortInlineVar:
                            i += 1;
                            break;
                        case OperandType.InlineVar:
                            i += 2;
                            break;
                        case OperandType.InlineI8:
                        case OperandType.InlineR:
                            i += 8;
                            break;
                        case OperandType.InlineSwitch:
                            var n = BitConverter.ToInt32(il, i);
                            i += 4 + (4 * n);
                            break;
                        case OperandType.InlineMethod:
                        case OperandType.InlineField:
                        case OperandType.InlineType:
                        case OperandType.InlineTok:
                            var token = BitConverter.ToInt32(il, i);
                            i += 4;
                            var member = method.Module.ResolveMember(token, typeArgs, methodArgs);
                            if (member is not null) found.Add((method, member));
                            break;
                        default:
                            i += 4;
                            break;
                    }
                }
            }
        }
        return found;
    }

    private static IEnumerable<Type> WithNested(Type type)
    {
        yield return type;
        foreach (var nested in type.GetNestedTypes(BindingFlags.Public | BindingFlags.NonPublic))
            foreach (var t in WithNested(nested))
                yield return t;
    }

    public static Type? DeclaringTypeOf(MemberInfo member) => member as Type ?? member.DeclaringType;
}
