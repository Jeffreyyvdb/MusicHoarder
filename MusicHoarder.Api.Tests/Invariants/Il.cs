using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;

namespace MusicHoarder.Api.Tests.Invariants;

/// <summary>
/// A minimal CIL reader over the compiled API assembly, for invariants that are about every call
/// site or every write in the shipped code rather than about one input.
/// </summary>
internal static class Il
{
    internal sealed record Instr(int Offset, OpCode Op, object? Operand, int[]? Targets = null);

    private static readonly Dictionary<short, OpCode> Codes = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Select(f => (OpCode)f.GetValue(null)!)
        .ToDictionary(o => o.Value);

    internal const BindingFlags All =
        BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    internal static Assembly Api { get; } = typeof(MusicHoarder.Api.Auth.AuthService).Assembly;

    internal static IEnumerable<MethodBase> MethodsOf(Type type) =>
        type.GetMethods(All).Cast<MethodBase>().Concat(type.GetConstructors(All));

    internal static IEnumerable<MethodBase> AllApiMethods() =>
        Api.GetTypes().SelectMany(MethodsOf);

    internal static List<Instr> Read(MethodBase method)
    {
        var body = method.GetMethodBody();
        if (body is null) return [];
        var il = body.GetILAsByteArray() ?? [];
        var module = method.Module;
        var typeArgs = method.DeclaringType is { IsGenericType: true } t ? t.GetGenericArguments() : null;
        var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
        var result = new List<Instr>();
        var pos = 0;
        while (pos < il.Length)
        {
            var start = pos;
            short value = il[pos++];
            if (value == 0xFE) value = unchecked((short)(0xFE00 | il[pos++]));
            var op = Codes[value];
            object? operand = null;
            int[]? targets = null;
            switch (op.OperandType)
            {
                case OperandType.InlineNone: break;
                case OperandType.ShortInlineBrTarget:
                    targets = [pos + 1 + (sbyte)il[pos]];
                    pos += 1;
                    break;
                case OperandType.InlineBrTarget:
                    targets = [pos + 4 + BitConverter.ToInt32(il, pos)];
                    pos += 4;
                    break;
                case OperandType.ShortInlineI:
                case OperandType.ShortInlineVar: pos += 1; break;
                case OperandType.InlineVar: pos += 2; break;
                case OperandType.InlineI8:
                case OperandType.InlineR: pos += 8; break;
                case OperandType.InlineSwitch:
                    var n = BitConverter.ToInt32(il, pos);
                    var baseOffset = pos + 4 + 4 * n;
                    targets = Enumerable.Range(0, n).Select(k => baseOffset + BitConverter.ToInt32(il, pos + 4 + 4 * k)).ToArray();
                    pos = baseOffset;
                    break;
                case OperandType.InlineMethod:
                case OperandType.InlineField:
                case OperandType.InlineTok:
                case OperandType.InlineType:
                    var token = BitConverter.ToInt32(il, pos);
                    pos += 4;
                    try { operand = module.ResolveMember(token, typeArgs, methodArgs); }
                    catch (ArgumentException) { operand = null; }
                    break;
                default: pos += 4; break;
            }
            result.Add(new Instr(start, op, operand, targets));
        }
        return result;
    }

    /// <summary>The method a compiler-generated body (lambda, local function, async or iterator state machine) was written in.</summary>
    internal static string OwnerKey(MethodBase method)
    {
        var name = method.Name;
        var type = method.DeclaringType!;
        string? owner = null;
        static string Inner(string n)
        {
            var t = n.TrimStart('<');
            return t[..t.IndexOf('>')];
        }
        if (name.StartsWith('<')) owner = Inner(name);
        while (type.Name.StartsWith('<') || type.GetCustomAttribute<CompilerGeneratedAttribute>() is not null && type.DeclaringType is not null)
        {
            if (owner is null && type.Name.StartsWith('<') && type.Name.IndexOf('>') > 1)
                owner = Inner(type.Name);
            if (type.DeclaringType is null) break;
            type = type.DeclaringType;
        }
        return $"{type.FullName}.{owner ?? name}";
    }

    /// <summary>The generic definition a constructed member came from, so call-graph nodes are unique.</summary>
    internal static MethodBase Definition(MethodBase method)
    {
        if (method is MethodInfo { IsGenericMethod: true, IsGenericMethodDefinition: false } mi)
            method = mi.GetGenericMethodDefinition();
        var declaring = method.DeclaringType;
        if (declaring is { IsGenericType: true, IsGenericTypeDefinition: false })
        {
            var def = declaring.GetGenericTypeDefinition();
            method = MethodsOf(def).First(m => m.MetadataToken == method.MetadataToken && m.Module == method.Module);
        }
        return method;
    }

    /// <summary>
    /// Every method reachable from <paramref name="roots"/> through calls, delegate creation,
    /// expression-tree method tokens and async/iterator state machines, following interface and
    /// virtual calls into every API implementation. Only API methods are expanded; the result also
    /// lists every external member the reachable code references.
    /// </summary>
    internal static (HashSet<MethodBase> Reached, List<(MethodBase From, MemberInfo To)> External) Closure(
        IEnumerable<MethodBase> roots)
    {
        var reached = new HashSet<MethodBase>();
        var external = new List<(MethodBase, MemberInfo)>();
        var queue = new Queue<MethodBase>();
        void Visit(MethodBase m)
        {
            m = Definition(m);
            if (m.Module.Assembly != Api) return;
            if (reached.Add(m)) queue.Enqueue(m);
        }
        foreach (var r in roots) Visit(r);
        while (queue.Count > 0)
        {
            var m = queue.Dequeue();
            var sm = m.GetCustomAttribute<StateMachineAttribute>();
            if (sm is not null)
                foreach (var mm in MethodsOf(sm.StateMachineType)) Visit(mm);
            foreach (var ins in Read(m))
            {
                switch (ins.Operand)
                {
                    case MethodBase target:
                        if (target.Module.Assembly == Api)
                        {
                            Visit(target);
                            foreach (var impl in Implementations(Definition(target))) Visit(impl);
                        }
                        else
                        {
                            external.Add((m, target));
                        }
                        break;
                    case FieldInfo field when field.Module.Assembly != Api:
                        external.Add((m, field));
                        break;
                    case FieldInfo field when field.IsStatic:
                        var cctor = field.DeclaringType?.TypeInitializer;
                        if (cctor is not null) Visit(cctor);
                        break;
                }
            }
        }
        return (reached, external);
    }

    private static readonly Dictionary<MethodBase, List<MethodBase>> ImplCache = [];

    private static List<MethodBase> Implementations(MethodBase target)
    {
        if (ImplCache.TryGetValue(target, out var cached)) return cached;
        var list = new List<MethodBase>();
        if (target is MethodInfo mi && (mi.IsVirtual || mi.IsAbstract) && target.DeclaringType is { } decl)
        {
            foreach (var t in Api.GetTypes())
            {
                if (t == decl || t.IsInterface) continue;
                if (decl.IsInterface)
                {
                    var iface = t.GetInterfaces().FirstOrDefault(i =>
                        i == decl || i.IsGenericType && decl.IsGenericTypeDefinition && i.GetGenericTypeDefinition() == decl);
                    if (iface is null || t.IsAbstract && !t.IsClass) continue;
                    InterfaceMapping map;
                    try { map = t.GetInterfaceMap(iface); }
                    catch (ArgumentException) { continue; }
                    for (var i = 0; i < map.InterfaceMethods.Length; i++)
                    {
                        if (Definition(map.InterfaceMethods[i]).MetadataToken == mi.MetadataToken)
                            list.Add(map.TargetMethods[i]);
                    }
                }
                else if (decl.IsAssignableFrom(t) || decl.IsGenericTypeDefinition)
                {
                    foreach (var m in t.GetMethods(All))
                    {
                        if (m.GetBaseDefinition() is { } b && Definition(b) == target) list.Add(m);
                    }
                }
            }
        }
        ImplCache[target] = list;
        return list;
    }
}
