using System.Reflection;
using System.Reflection.Emit;

namespace MusicHoarder.Api.Tests.Invariants;

internal static class InvariantKit
{
    public static bool Deep => Environment.GetEnvironmentVariable("MH_INVARIANTS_DEEP") == "1";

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

    public static IEnumerable<T[]> Subsets<T>(IReadOnlyList<T> items)
    {
        for (var mask = 0; mask < 1 << items.Count; mask++)
            yield return items.Where((_, i) => (mask & (1 << i)) != 0).ToArray();
    }

    public static IReadOnlyList<(MethodBase Site, MemberInfo Target)> ReferencedMembers(Type type)
    {
        var found = new List<(MethodBase, MemberInfo)>();
        foreach (var method in WithNested(type).SelectMany(Il.MethodsOf))
            foreach (var instr in Il.Read(method))
            {
                if (instr.Operand is MemberInfo member)
                    found.Add((method, member));
                else if (instr.Op.OperandType is OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineType or OperandType.InlineTok)
                    throw new InvalidOperationException($"unresolved token in {method.DeclaringType?.Name}.{method.Name} at IL_{instr.Offset:x4}");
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
