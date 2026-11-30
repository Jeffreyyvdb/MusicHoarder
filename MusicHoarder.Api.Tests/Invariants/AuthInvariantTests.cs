using System.Reflection;
using System.Reflection.Emit;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MusicHoarder.Api.Auth;
using MusicHoarder.Api.Endpoints;
using MusicHoarder.Api.Persistence;
using MusicHoarder.Api.Tests.Auth;

namespace MusicHoarder.Api.Tests.Invariants;

public class AuthInvariantTests
{
    // ---- Capabilities -------------------------------------------------------------------------

    [Fact]
    public void CapabilityDefaults_All_is_every_defined_flag()
    {
        var union = Enum.GetValues<Capability>().Aggregate(Capability.None, (a, c) => a | c);
        Assert.Equal(union, CapabilityDefaults.All);
    }

    /// <summary>
    /// Bounded over every role value the enum defines plus one undefined value, every stored
    /// capability mask over the defined bits and one undefined high bit, and every queried mask
    /// over the same bits: Can is a bitwise function of (role, stored, query), so these are all
    /// of its cases.
    /// </summary>
    [Fact]
    public void Admin_holds_every_capability_whatever_is_stored_and_no_one_else_gains_a_flag()
    {
        var bits = Enum.GetValues<Capability>().Where(c => c != Capability.None).Append((Capability)(1 << 30)).ToArray();
        var masks = Enumerable.Range(0, 1 << bits.Length)
            .Select(m => bits.Where((_, i) => (m & (1 << i)) != 0).Aggregate(Capability.None, (a, c) => a | c))
            .ToList();
        var roles = Enum.GetValues<UserRole>().Append((UserRole)99).ToList();
        var cases = 0;
        foreach (var role in roles)
        foreach (var stored in masks)
        {
            var user = new CurrentUser(Guid.NewGuid(), "x@test.local", role, null, stored);
            foreach (var query in masks)
            {
                cases++;
                var expected = role == UserRole.Admin
                    ? (CapabilityDefaults.All & query) == query
                    : (stored & query) == query;
                Assert.True(expected == user.Can(query), $"role={role} stored={stored} query={query}");
            }
            if (role == UserRole.Admin)
                Assert.All(Enum.GetValues<Capability>(), c => Assert.True(user.Can(c), $"admin lacks {c} with stored={stored}"));
        }
        Assert.Equal(roles.Count * masks.Count * masks.Count, cases);
    }

    /// <summary>
    /// Every read of the raw <see cref="CurrentUser.Capabilities"/> in the compiled API, outside the
    /// record's own members. Authorization must go through <see cref="CurrentUser.Can"/> or
    /// <see cref="CurrentUser.Effective"/>.
    /// </summary>
    [Fact]
    public void Nothing_reads_the_raw_capability_column_of_the_current_user()
    {
        var getter = typeof(CurrentUser).GetProperty(nameof(CurrentUser.Capabilities))!.GetMethod!;
        var readers = Il.AllApiMethods()
            .Where(m => m.DeclaringType != typeof(CurrentUser))
            .Where(m => Il.Read(m).Any(i => i.Operand is MethodBase mb && mb == getter))
            .Select(Il.OwnerKey)
            .Distinct()
            .ToList();
        Assert.True(readers.Count == 0, "reads CurrentUser.Capabilities directly: " + string.Join("; ", readers));
    }

    // ---- Session cache invalidation -----------------------------------------------------------

    private static readonly HashSet<string> CachedUserMembers =
    [
        nameof(User.Role), nameof(User.Capabilities), nameof(User.IsDisabled), nameof(User.Email),
        nameof(User.DisplayName), nameof(User.Id),
    ];

    private static readonly HashSet<string> CachedSessionMembers =
    [
        nameof(Session.RevokedAtUtc), nameof(Session.ExpiresAtUtc), nameof(Session.UserId), nameof(Session.Id),
    ];

    internal sealed record Write(string Owner, string What, int Offset);

    /// <summary>
    /// Every write in the compiled API that can change what <see cref="AuthService"/> caches for a
    /// session: a setter on a <see cref="User"/> or <see cref="Session"/> that the cached entry or the
    /// <see cref="CurrentUser"/> built from it carries, applied to an entity that already existed (an
    /// object initializer on a new row is not a change), plus every removal or bulk update/delete of
    /// those two tables. Found by a stack simulation over each method's IL, so a write through a
    /// local, a parameter or a loop variable all count.
    /// </summary>
    internal static List<Write> CacheRelevantWrites()
    {
        var writes = new List<Write>();
        foreach (var method in Il.AllApiMethods())
        {
            foreach (var (offset, what) in ExistingEntityWrites(method))
                writes.Add(new Write(Il.OwnerKey(method), what, offset));
        }
        return writes;
    }

    private static IEnumerable<(int Offset, string What)> ExistingEntityWrites(MethodBase method)
    {
        var body = method.GetMethodBody();
        if (body is null) yield break;
        var code = Il.Read(method);
        var handlerStarts = body.ExceptionHandlingClauses
            .ToDictionary(c => c.HandlerOffset, c => c.Flags is ExceptionHandlingClauseOptions.Clause or ExceptionHandlingClauseOptions.Filter ? 1 : 0);
        var saved = new Dictionary<int, List<string>>();
        List<string>? stack = [];
        foreach (var ins in code)
        {
            if (handlerStarts.TryGetValue(ins.Offset, out var depth))
                stack = Enumerable.Repeat("exc", depth).ToList();
            else if (saved.TryGetValue(ins.Offset, out var s) && (stack is null || stack.Count != s.Count))
                stack = [.. s];
            stack ??= [];

            if (ins.Operand is MethodInfo target)
            {
                var hit = Classify(target, ins.Op, stack);
                if (hit is not null) yield return (ins.Offset, hit);
            }

            Step(ins, stack, method, code, saved, out var stops);
            if (stops) stack = null;
        }
    }

    private static string? Classify(MethodInfo target, OpCode op, List<string> stack)
    {
        var declaring = target.DeclaringType;
        if ((declaring == typeof(User) || declaring == typeof(Session)) && target.Name.StartsWith("set_"))
        {
            var member = target.Name[4..];
            var relevant = declaring == typeof(User) ? CachedUserMembers : CachedSessionMembers;
            var receiver = stack.Count >= 2 ? stack[^2] : "?";
            if (receiver == "new:" + declaring.Name) return null;
            return relevant.Contains(member) ? $"{declaring.Name}.{member}" : null;
        }
        Type? entity = null;
        if (declaring is { IsGenericType: true } && declaring.GetGenericTypeDefinition() == typeof(DbSet<>)
            && target.Name is "Remove" or "RemoveRange" or "Update" or "UpdateRange" or "Attach" or "AttachRange")
            entity = declaring.GetGenericArguments()[0];
        else if (target.IsGenericMethod && target.Name is "Remove" or "RemoveRange" or "Update" or "ExecuteDelete" or "ExecuteDeleteAsync" or "ExecuteUpdate" or "ExecuteUpdateAsync")
            entity = target.GetGenericArguments()[0];
        if (entity == typeof(User) || entity == typeof(Session))
            return $"{entity.Name}.{target.Name}";
        return null;
    }

    private static int Pops(StackBehaviour b) => b switch
    {
        StackBehaviour.Pop0 => 0,
        StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
        StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or StackBehaviour.Popi_popi8
            or StackBehaviour.Popi_popr4 or StackBehaviour.Popi_popr8 or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi => 2,
        StackBehaviour.Popi_popi_popi or StackBehaviour.Popref_popi_popi or StackBehaviour.Popref_popi_popi8
            or StackBehaviour.Popref_popi_popr4 or StackBehaviour.Popref_popi_popr8 or StackBehaviour.Popref_popi_popref
            or StackBehaviour.Popref_popi_pop1 => 3,
        _ => 0,
    };

    private static int Pushes(StackBehaviour b) => b switch
    {
        StackBehaviour.Push0 => 0,
        StackBehaviour.Push1_push1 => 2,
        StackBehaviour.Push1 or StackBehaviour.Pushi or StackBehaviour.Pushi8 or StackBehaviour.Pushr4
            or StackBehaviour.Pushr8 or StackBehaviour.Pushref => 1,
        _ => 0,
    };

    private static void Step(Il.Instr ins, List<string> stack, MethodBase method, List<Il.Instr> code,
        Dictionary<int, List<string>> saved, out bool stops)
    {
        stops = false;
        var op = ins.Op;
        if (op == OpCodes.Dup)
        {
            stack.Add(stack.Count > 0 ? stack[^1] : "?");
            return;
        }
        int pops, pushes;
        if (ins.Operand is MethodBase mb && (op == OpCodes.Call || op == OpCodes.Callvirt || op == OpCodes.Newobj))
        {
            pops = mb.GetParameters().Length + (!mb.IsStatic && op != OpCodes.Newobj ? 1 : 0);
            pushes = op == OpCodes.Newobj || mb is MethodInfo { ReturnType: var rt } && rt != typeof(void) ? 1 : 0;
        }
        else if (op == OpCodes.Calli)
        {
            pops = 0;
            pushes = 0;
        }
        else if (op == OpCodes.Ret)
        {
            pops = stack.Count;
            pushes = 0;
        }
        else
        {
            pops = op.StackBehaviourPop == StackBehaviour.Varpop ? 0 : Pops(op.StackBehaviourPop);
            pushes = Pushes(op.StackBehaviourPush);
        }
        for (var i = 0; i < pops && stack.Count > 0; i++) stack.RemoveAt(stack.Count - 1);
        if (op == OpCodes.Newobj && ins.Operand is ConstructorInfo ctor)
            stack.Add("new:" + ctor.DeclaringType!.Name);
        else
            for (var i = 0; i < pushes; i++) stack.Add("v");

        if (op.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch)
        {
            foreach (var target in ins.Targets ?? [])
                saved.TryAdd(target, [.. stack]);
        }
        if (op.FlowControl is FlowControl.Branch or FlowControl.Return or FlowControl.Throw)
            stops = true;
    }

    private static readonly MethodInfo[] Invalidators =
    [
        typeof(IAuthService).GetMethod(nameof(IAuthService.InvalidateSession))!,
        typeof(IAuthService).GetMethod(nameof(IAuthService.InvalidateUser))!,
        typeof(AuthService).GetMethod(nameof(AuthService.InvalidateSession))!,
        typeof(AuthService).GetMethod(nameof(AuthService.InvalidateUser))!,
    ];

    /// <summary>
    /// Owners (source methods, with their lambdas and async bodies folded in) that write a cached
    /// field and contain no call to InvalidateSession/InvalidateUser after a save.
    /// </summary>
    internal static SortedDictionary<string, SortedSet<string>> UninvalidatedWrites()
    {
        var byOwner = new Dictionary<string, List<MethodBase>>();
        foreach (var m in Il.AllApiMethods())
        {
            var key = Il.OwnerKey(m);
            if (!byOwner.TryGetValue(key, out var list)) byOwner[key] = list = [];
            list.Add(m);
        }

        var result = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        foreach (var write in CacheRelevantWrites())
        {
            var invalidatesAfterSave = byOwner[write.Owner].Any(m =>
            {
                var code = Il.Read(m);
                var save = code.FindIndex(i => i.Operand is MethodBase t && t.Name.StartsWith("SaveChanges", StringComparison.Ordinal)
                    || i.Operand is MethodBase t2 && t2.Name == "SaveSkippingVanishedRowsAsync");
                var inv = code.FindLastIndex(i => i.Operand is MethodBase t && Invalidators.Contains(t));
                return inv >= 0 && (save < 0 || inv > save);
            });
            if (invalidatesAfterSave) continue;
            if (!result.TryGetValue(write.Owner, out var set)) result[write.Owner] = set = new(StringComparer.Ordinal);
            set.Add(write.What);
        }
        return result;
    }

    /// <summary>
    /// The writes that leave a cached session as it was, each with why that is safe, plus one that is
    /// not (pinned in the counterexample test below). Anything new fails here.
    /// </summary>
    private static readonly Dictionary<string, string[]> KnownUninvalidated = new()
    {
        // Session.ExpiresAtUtc: the sliding extension writes the very object it then caches.
        ["MusicHoarder.Api.Auth.AuthService.ResolveSessionAsync"] = ["Session.ExpiresAtUtc"],
        // Re-enabling a disabled member: a disabled user's sessions never enter the cache
        // (ResolveSessionAsync returns null before caching), so there is nothing stale to drop.
        ["MusicHoarder.Api.Auth.AuthService.AcceptInviteAsync"] = ["User.IsDisabled"],
        // Startup only, before any request is served.
        ["MusicHoarder.Api.Auth.DemoSeederHostedService.UpdateUserEmailsAsync"] = ["User.Email"],
        // The counterexample: renaming yourself leaves GET /api/auth/me on the old name for the TTL.
        ["MusicHoarder.Api.Endpoints.AuthEndpoints.UpdateMe"] = ["User.DisplayName"],
    };

    [Fact]
    public void Every_write_to_a_cached_user_or_session_field_is_followed_by_an_invalidation()
    {
        var found = UninvalidatedWrites();
        var unexpected = found
            .Where(kv => !KnownUninvalidated.TryGetValue(kv.Key, out var known) || !kv.Value.IsSubsetOf(known))
            .Select(kv => $"{kv.Key}: {string.Join(",", kv.Value)}")
            .ToList();
        Assert.True(unexpected.Count == 0, "writes a cached field without invalidating after the save: " + string.Join("; ", unexpected));
        var stale = KnownUninvalidated.Keys.Where(k => !found.ContainsKey(k)).ToList();
        Assert.True(stale.Count == 0, "known exceptions that no longer occur (tighten the list): " + string.Join("; ", stale));
        Assert.True(CacheRelevantWrites().Count >= 10, "the scan found almost no writes; it is not looking at the right code");
    }

    [Fact]
    public void The_scan_sees_the_invalidating_writers_it_must_see()
    {
        var owners = CacheRelevantWrites().Select(w => w.Owner).ToHashSet();
        Assert.Contains("MusicHoarder.Api.Auth.AuthService.RevokeAsync", owners);
        Assert.Contains("MusicHoarder.Api.Endpoints.FriendsEndpoints.RemoveFriend", owners);
        Assert.Contains("MusicHoarder.Api.Auth.AuthService.TrimDemoSessionsAsync", owners);
    }

    [Fact(Skip = "counterexample: PATCH /api/auth/me saves User.DisplayName without IAuthService.InvalidateUser, so the cached session serves the old name for up to 30 s")]
    public async Task Renaming_yourself_is_visible_on_the_next_request()
    {
        var (displayName, _) = await RenameAndResolve();
        Assert.Equal("Renamed", displayName);
    }

    [Fact]
    public async Task Counterexample_renaming_yourself_keeps_the_old_name_in_the_session_cache()
    {
        var (cachedName, storedName) = await RenameAndResolve();
        Assert.Equal("Owner", cachedName);
        Assert.Equal("Renamed", storedName);
    }

    private static async Task<(string? Cached, string? Stored)> RenameAndResolve()
    {
        var (auth, ctx) = MakeAuth(demoSessionLimit: 500);
        Guid sessionId;
        await using (var db = ctx())
        {
            var session = new Session
            {
                Id = Guid.NewGuid(), UserId = WellKnownUsers.OwnerId,
                IssuedAtUtc = DateTime.UtcNow, ExpiresAtUtc = DateTime.UtcNow.AddDays(30),
            };
            db.Sessions.Add(session);
            await db.SaveChangesAsync();
            sessionId = session.Id;
        }

        var before = await auth.ResolveSessionAsync(sessionId, default);
        Assert.Equal("Owner", before!.Value.User.DisplayName);

        await using (var db = ctx())
        {
            var me = before.Value.User;
            var accessor = new TestCurrentUserAccessor(new CurrentUser(me.Id, me.Email, me.Role, me.DisplayName, me.Capabilities));
            var result = await AuthEndpoints.UpdateMe(new UpdateMeBody("Renamed"), accessor, db, default);
            Assert.Equal(StatusCodes.Status200OK, (result as IStatusCodeHttpResult)?.StatusCode);
        }

        var after = await auth.ResolveSessionAsync(sessionId, default);
        await using var verify = ctx();
        return (after!.Value.User.DisplayName, (await verify.Users.SingleAsync(u => u.Id == WellKnownUsers.OwnerId)).DisplayName);
    }

    // ---- Demo session cap ---------------------------------------------------------------------

    /// <summary>
    /// Bounded: limit 1-4; 0-5 live demo sessions before the login, each issued at one of two
    /// instants (so ties on IssuedAtUtc occur and the Id tie-break decides); 0-2 ended demo sessions
    /// (one revoked, one expired); one live session of another account. The trim compares only
    /// IssuedAtUtc, Id and the live/ended predicate, so two instants already produce every ordering
    /// shape; backlogs stay far below the 500-row batch, which is the documented exception.
    /// </summary>
    [Fact]
    public async Task A_demo_login_keeps_exactly_the_newest_live_sessions_up_to_the_limit_and_drops_ended_ones()
    {
        var cases = 0;
        var t0 = DateTime.UtcNow.AddHours(-2);
        for (var limit = 1; limit <= 4; limit++)
        for (var live = 0; live <= 5; live++)
        for (var stamps = 0; stamps < 1 << live; stamps++)
        for (var ended = 0; ended <= 2; ended++)
        {
            cases++;
            var (auth, ctx) = MakeAuth(limit);
            var prior = new List<Session>();
            Session other;
            await using (var db = ctx())
            {
                for (var i = 0; i < live; i++)
                {
                    prior.Add(new Session
                    {
                        Id = new Guid(i + 1, 0, 0, new byte[8]),
                        UserId = WellKnownUsers.DemoId,
                        IssuedAtUtc = t0.AddMinutes((stamps >> i & 1) == 1 ? 10 : 0),
                        ExpiresAtUtc = DateTime.UtcNow.AddDays(10),
                    });
                }
                for (var i = 0; i < ended; i++)
                {
                    prior.Add(new Session
                    {
                        Id = new Guid(100 + i, 0, 0, new byte[8]),
                        UserId = WellKnownUsers.DemoId,
                        IssuedAtUtc = t0.AddMinutes(20),
                        ExpiresAtUtc = i == 0 ? DateTime.UtcNow.AddDays(10) : DateTime.UtcNow.AddMinutes(-1),
                        RevokedAtUtc = i == 0 ? DateTime.UtcNow.AddMinutes(-5) : null,
                    });
                }
                other = new Session
                {
                    Id = new Guid(999, 0, 0, new byte[8]), UserId = WellKnownUsers.OwnerId,
                    IssuedAtUtc = t0, ExpiresAtUtc = DateTime.UtcNow.AddDays(10),
                };
                db.Sessions.AddRange(prior);
                db.Sessions.Add(other);
                await db.SaveChangesAsync();
            }

            var created = await auth.StartDemoSessionAsync(null, null, default);
            Assert.NotNull(created);

            var keptOld = prior.Take(live)
                .OrderBy(s => s.IssuedAtUtc).ThenBy(s => s.Id)
                .Skip(Math.Max(0, live - (limit - 1)))
                .Select(s => s.Id);
            var expected = keptOld.Append(created!.Id).Append(other.Id).Order().ToList();

            await using var verify = ctx();
            var actual = (await verify.Sessions.Select(s => s.Id).ToListAsync()).Order().ToList();
            Assert.True(expected.SequenceEqual(actual),
                $"limit={limit} live={live} stamps={Convert.ToString(stamps, 2)} ended={ended}: expected [{string.Join(",", expected)}] got [{string.Join(",", actual)}]");
        }
        Assert.Equal(4 * Enumerable.Range(0, 6).Sum(n => 1 << n) * 3, cases);
    }

    private static (IAuthService Auth, Func<MusicHoarderDbContext> Ctx) MakeAuth(int demoSessionLimit)
    {
        var options = new DbContextOptionsBuilder<MusicHoarderDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        using (var seed = new MusicHoarderDbContext(options))
        {
            seed.Users.AddRange(
                new User
                {
                    Id = WellKnownUsers.OwnerId, Email = "owner@example.com",
                    EmailNormalized = User.Normalize("owner@example.com"), DisplayName = "Owner",
                    Role = UserRole.Admin, CreatedAtUtc = DateTime.UtcNow,
                },
                new User
                {
                    Id = WellKnownUsers.DemoId, Email = "demo@example.com",
                    EmailNormalized = User.Normalize("demo@example.com"), DisplayName = "Demo",
                    Role = UserRole.Demo, CreatedAtUtc = DateTime.UtcNow,
                });
            seed.SaveChanges();
        }
        var services = new ServiceCollection();
        services.AddScoped(_ => new MusicHoarderDbContext(options));
        var auth = new AuthService(
            services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            new ConsoleMagicLinkSender(NullLogger<ConsoleMagicLinkSender>.Instance),
            new HostEnv(),
            new Monitor<AuthOptions>(new AuthOptions { SessionLifetimeDays = 30, DemoSessionLimit = demoSessionLimit }),
            NullLogger<AuthService>.Instance);
        return (auth, () => new MusicHoarderDbContext(options));
    }

    private sealed class HostEnv : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Development";
        public string ApplicationName { get; set; } = "tests";
        public string ContentRootPath { get; set; } = "/";
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class Monitor<T>(T value) : IOptionsMonitor<T> where T : class
    {
        public T CurrentValue => value;
        public T Get(string? name) => value;
        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }
}
